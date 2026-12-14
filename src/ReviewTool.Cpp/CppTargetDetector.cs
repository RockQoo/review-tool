using System.Text.RegularExpressions;
using ReviewTool.Core;

namespace ReviewTool.Cpp;

// 폴더 하나를 보고 분석 설정(TargetConfig)을 제안한다. 사람이 json 을 손으로 쓰지 않아도 되게 하는 것이 목적이고,
// 결과는 화면에서 고친 뒤 저장한다.
public static partial class CppTargetDetector
{
    // 게임 서버에서 흔한 패킷 핸들러 등록 모양. 앞의 것이 더 구체적이다.
    public static readonly EntryPreset[] Presets =
    [
        new("멤버 함수 등록", @"Register\(\s*(?:this\s*,\s*)?&(?<class>\w+)::(?<method>\w+)\s*\)", [],
            "dispatcher.Register(this, &Class::HandleX) / Register(&Class::HandleX)", Kind: EntryKind.Packet),
        new("핸들러 표 대입", @"\[\s*[\w:]+\s*\]\s*=\s*&(?<class>\w+)::(?<method>\w+)", [],
            "handlers[PacketId::X] = &Class::HandleX", Kind: EntryKind.Packet),
        new("OnPacket 구현", @"^void[ \t]+(?<class>\w+)::(?<method>OnPacket\w*)[ \t]*\(", ["**/*.cpp"],
            "void XxxHandler::OnPacket(...) 처럼 수신 함수를 직접 구현한 곳", Kind: EntryKind.Packet),
        // 들여쓰기 없는 줄(= 함수 정의)만. 본문 안의 Foo::HandleX( 호출은 들여쓰기가 있어 걸리지 않는다.
        new("Handle 로 시작하는 함수", @"^(?:[\w:<>,\*&]+[ \t]+)*(?<class>\w+)::(?<method>Handle\w+)[ \t]*\(", ["**/*.cpp"],
            "등록 코드를 못 찾을 때 쓰는 넓은 규칙: .cpp 의 Class::HandleXxx 정의 전부", Kind: EntryKind.Packet),
        // 시작 흐름(main → Init) 용. 다른 규칙과 상관없이 찾으면 켠다.
        new("시작 함수", @"^(?:int|auto)[ \t]+(?<method>w?main)[ \t]*\(", ["**/*.cpp"],
            "int main(...) — 설정 로딩·스레드·핸들러 등록·리스너 순서를 흐름 요약으로 본다", Kind: EntryKind.Start),
        // 단위 테스트도 흐름을 보는 진입점이다(테스트 → 라이브러리 함수). 묶음 = 테스트 묶음(Suite).
        new("gtest 테스트", @"^TEST(?:_F|_P)?\(\s*(?<class>\w+)\s*,\s*(?<method>\w+)\s*\)", ["**/*.cpp"],
            "TEST(Suite, Name) / TEST_F / TEST_P — 테스트가 부르는 라이브러리 함수 흐름", IsMacro: true, Kind: EntryKind.Test),
    ];

    private static readonly string[] s_thirdPartyNames =
        ["3rd", "3rdparty", "third_party", "thirdparty", "external", "externals", "vendor", "deps", "extern"];

    // Presets 배치: 앞 3개는 등록 코드를 직접 찾는 규칙, 4번째는 넓은 규칙(앞 규칙이 하나도 안 걸릴 때만 켬),
    // 그 뒤는 따로 켜는 규칙(시작·테스트)
    private const Int32 SpecificPresetCount = 3;
    private const Int32 BroadPresetIndex = SpecificPresetCount;
    private const Int32 IndependentPresetStart = BroadPresetIndex + 1;
    // 안내에 보이는 예시 수
    private const Int32 MaxSamples = 4;
    // 서드파티·빌드 결과 폴더를 찾는 깊이
    private const Int32 ExcludeScanDepth = 3;

    public static TargetSuggestion Suggest(string folder, string? name = null)
    {
        var root = Path.GetFullPath(folder).TrimEnd('\\', '/');
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"폴더가 없음: {root}");
        }
        var notes = new List<string>();
        var config = new TargetConfig
        {
            Name = SanitizeName(name ?? Path.GetFileName(root)),
            Root = root,
            Language = "cpp",
            HideCallees = [@"^Log::", @"^spdlog::", @"^fmt::", @"^testing::"],
        };

        SetCompileOptions(root, config, notes);
        ExcludeThirdPartyAndBuildOutput(root, config);

        var filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
        var sourceCount = CompileDatabase.EnumerateSources(root, filter, config.ExcludePatterns).Count();
        if (sourceCount == 0)
        {
            notes.Add("분석 범위에 .cpp 가 없습니다. include/exclude 를 확인하세요.");
        }

        var presets = ChooseEntryRules(root, config, filter, notes);
        return new TargetSuggestion(config, presets, notes, sourceCount);
    }

    // 1) 컴파일 옵션: vcxproj > compile_flags.txt > 추측
    private static void SetCompileOptions(string root, TargetConfig config, List<string> notes)
    {
        var projects = SourceFiles.Enumerate(root, CompileDatabase.IsVcxproj)
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
            .Where(p => !IsThirdParty(p) && !IsBuildOutput(p))
            .ToList();
        if (projects.Count > 0)
        {
            config.Cpp.CompileFrom = "vcxproj";
            // vcxproj 들이 있는 최상위 폴더를 분석 범위로. 루트에 바로 있으면 전체.
            var tops = projects.Select(p => p.Contains('/') ? p[..p.IndexOf('/')] : "").Distinct().ToList();
            if (!tops.Contains(""))
            {
                config.IncludePatterns = tops.Select(t => t + "/**").ToList();
            }
            notes.Add($"Visual Studio 프로젝트 {projects.Count}개에서 include 경로와 define 을 읽습니다.");
            return;
        }
        SetFlagsOptions(root, config, notes);
    }

    // 프로젝트 파일이 없을 때: compile_flags.txt 가 있으면 그 옵션, 없으면 include 경로 추측
    private static void SetFlagsOptions(string root, TargetConfig config, List<string> notes)
    {
        config.Cpp.CompileFrom = "flags";
        var flagsFile = Path.Combine(root, "compile_flags.txt");
        if (File.Exists(flagsFile))
        {
            ReadCompileFlags(flagsFile, config);
            notes.Add("compile_flags.txt 의 옵션을 씁니다.");
        }
        else
        {
            config.Cpp.ExtraIncludeDirs = GuessIncludeDirs(root);
            notes.Add(
                "프로젝트 파일이 없어 include 경로를 추측했습니다(헤더가 있는 src/include 폴더). 해석이 틀리면 cpp.extraIncludeDirs 를 고치세요.");
        }
    }

    // 2) 서드파티·빌드 결과 폴더는 범위에서 뺀다(범위 밖 함수는 "외부"로 보이고 들어가지 않는다).
    //    빌드 폴더에는 CMake 가 만든 .cpp(컴파일러 확인용)가 있어 빼지 않으면 진입점·소스로 섞인다.
    private static void ExcludeThirdPartyAndBuildOutput(string root, TargetConfig config)
    {
        foreach (var dir in SourceFiles.Directories(root, maxDepth: ExcludeScanDepth))
        {
            var rel = Path.GetRelativePath(root, dir).Replace('\\', '/');
            var leafName = Path.GetFileName(dir).ToLowerInvariant();
            if ((s_thirdPartyNames.Contains(leafName) || s_buildOutputNames.Contains(leafName)) &&
                !config.ExcludePatterns.Any(e =>
                    rel.StartsWith(e.TrimEnd('*', '/'), StringComparison.OrdinalIgnoreCase)))
            {
                config.ExcludePatterns.Add(rel + "/**");
            }
        }
    }

    // 3) 진입점 규칙: 실제로 걸리는 것을 세어 켤 규칙을 고른다. 규칙마다 걸린 수·예시를 돌려준다.
    private static List<DetectedPreset> ChooseEntryRules(string root, TargetConfig config, Func<string, bool> filter,
                                                         List<string> notes)
    {
        var presets = CountPresetMatches(root, config, filter);
        var specificPresets = presets.Take(SpecificPresetCount).Where(d => d.Matches > 0).ToList();
        var chosenPresets = specificPresets.Count > 0
            ? specificPresets
            : presets.Skip(BroadPresetIndex).Take(1).Where(d => d.Matches > 0).ToList();
        chosenPresets.AddRange(presets.Skip(IndependentPresetStart).Where(d => d.Matches > 0));
        foreach (var d in presets)
        {
            d.IsEnabled = chosenPresets.Contains(d);
        }
        config.EntryPoints = chosenPresets.Select(d => d.Preset.ToRule()).ToList();
        if (chosenPresets.Count == 0)
        {
            notes.Add("패킷 핸들러 모양을 찾지 못했습니다. targets/<이름>.json 의 entryPoints 에 정규식을 직접 적어야 합니다.");
        }
        return presets;
    }

    // 규칙 네 개를 한 번의 파일 순회로 센다
    private static List<DetectedPreset> CountPresetMatches(string root, TargetConfig config, Func<string, bool> filter)
    {
        var rules = Presets.Select(p => p.ToRule()).ToList();
        var probe = new TargetConfig { Root = root, ExcludePatterns = config.ExcludePatterns, EntryPoints = rules };
        var candidates = CppTraceAnalyzer.FindEntryPoints(probe, filter);
        var presets = new List<DetectedPreset>();
        for (var i = 0; i < Presets.Length; i++)
        {
            var matches = candidates.Where(f => ReferenceEquals(f.Rule, rules[i])).ToList();
            var samples = matches.Select(f => f.ClassName is null ? f.Method : $"{f.ClassName}::{f.Method}")
                .Distinct().Take(MaxSamples).ToList();
            presets.Add(
                new DetectedPreset(Presets[i], matches.Select(f => (f.ClassName, f.Method)).Distinct().Count(),
                                   samples));
        }
        return presets;
    }

    public static string SanitizeName(string name) => TargetConfig.SanitizeName(name);

    private static bool IsThirdParty(string relativePath) =>
        relativePath.Split('/').Any(p => s_thirdPartyNames.Contains(p.ToLowerInvariant()));

    // CMake 가 만든 VS 솔루션(build/vs/*.vcxproj)은 원본 프로젝트가 아니다. 이걸 잡으면 분석 범위가 build/** 가 된다.
    private static readonly string[] s_buildOutputNames =
        ["build", "out", "bin", "obj", "cmake-build-debug", "cmake-build-release"];

    private static bool IsBuildOutput(string relativePath) =>
        relativePath.Split('/').SkipLast(1).Any(p => s_buildOutputNames.Contains(p.ToLowerInvariant()));

    private static void ReadCompileFlags(string path, TargetConfig config)
    {
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("-I", StringComparison.Ordinal) && line.Length > 2)
            {
                config.Cpp.ExtraIncludeDirs.Add(line[2..]);
            }
            else if (line.StartsWith("-D", StringComparison.Ordinal) && line.Length > 2)
            {
                config.Cpp.ExtraDefines.Add(line[2..]);
            }
            else if (line.StartsWith("-std=", StringComparison.Ordinal))
            {
                config.Cpp.Standard = line["-std=".Length..];
            }
        }
    }

    // include 폴더를 찾는 깊이
    private const Int32 IncludeScanDepth = 6;

    private static List<string> GuessIncludeDirs(string root)
    {
        var dirs = new List<string> { "." };
        foreach (var dir in SourceFiles.Directories(root, maxDepth: IncludeScanDepth))
        {
            var rel = Path.GetRelativePath(root, dir).Replace('\\', '/');
            var leaf = Path.GetFileName(dir).ToLowerInvariant();
            if (IsThirdParty(rel) || leaf is not ("src" or "include" or "source"))
            {
                continue;
            }
            if (Directory.EnumerateFiles(dir, "*.h*", SearchOption.TopDirectoryOnly).Any())
            {
                dirs.Add(rel);
            }
        }
        return dirs;
    }

}
