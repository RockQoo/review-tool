using ReviewTool.Core;

namespace ReviewTool.CSharp;

// C# 폴더를 보고 분석 설정을 제안한다(C++ 감지기와 같은 모양의 TargetSuggestion).
public static class CSharpTargetDetector
{
    // 앞의 셋이 구체적인 등록 모양, 넷째는 넓은 규칙(앞의 것이 하나도 없을 때만), 다섯째·여섯째는 찾으면 함께 켠다.
    public static readonly EntryPreset[] Presets =
    [
        new("메서드 등록",
            @"\bRegister\w*\s*(?:<[^>()]*>)?\s*\(\s*(?:[\w.]+\s*,\s*)?" +
            @"(?:(?<class>[A-Z]\w*)\.|[a-z_]\w*\.)?(?<method>[A-Z]\w+)\s*\)", ["**/*.cs"],
            "dispatcher.Register(PacketId.X, HandleX) / Register<C2SLogin>(OnLogin) 처럼 메서드 이름을 넘기는 등록",
            Kind: EntryKind.Packet),
        new("핸들러 특성",
            @"\[\s*(?:Packet)?Handler\b[^\]]*\]\s*(?:\[[^\]]*\]\s*)*" +
            @"(?:(?:public|internal|private|protected|static|async|override|virtual)\s+)*" +
            @"[\w<>\[\]?.,]+\s+(?<method>\w+)\s*\(", ["**/*.cs"],
            "[PacketHandler(...)] 처럼 특성을 단 메서드", Kind: EntryKind.Packet),
        new("API 컨트롤러 액션",
            @"\[\s*Http(?:Get|Post|Put|Delete|Patch)\b[^\]]*\]\s*(?:\[[^\]]*\]\s*)*public\s+(?:async\s+)?" +
            @"[\w<>\[\]?.,]+\s+(?<method>\w+)\s*\(", ["**/*.cs"],
            "[HttpPost] public ... Action(...) — 웹 API 서버", Kind: EntryKind.Packet),
        new("Handle 로 시작하는 메서드",
            @"^[ \t]*(?:(?:public|internal|private|protected|static|async|override|virtual)\s+)+" +
            @"[\w<>\[\]?.,]+\s+(?<method>Handle\w+)\s*\(", ["**/*.cs"],
            "등록 코드를 못 찾을 때 쓰는 넓은 규칙: HandleXxx 메서드 정의 전부", Kind: EntryKind.Packet),
        new("시작 함수", @"\bstatic\s+(?:async\s+)?(?:void|int|Task(?:<int>)?)\s+(?<method>Main)\s*\(", ["**/*.cs"],
            "static void Main(...) — 시작 순서를 흐름 요약으로 본다(최상위 문(top-level statements)은 아직 못 잡음)", Kind: EntryKind.Start),
    ];

    // C# 패킷 모양(PacketId.X, case PacketId.X). C++ 기본값은 PacketId::X 라 C# 대상에는 이것을 쓴다.
    public static MessageChannel DefaultPacket() => new()
    {
        Name = "패킷",
        IsCrossProcess = true,
        Send = @"\bSend\w*\s*(?:<[^>()]*>)?\s*\(",
        Key = @"\b(?:PacketId|PacketType|Opcode|MsgId|ProtocolId)\.(?<key>\w+)" +
            @"|\bnew\s+(?<key>[A-Z][A-Za-z0-9]?2[A-Z]\w+)\b",
        KeyName = @"^[A-Z][A-Za-z0-9]?2[A-Z]\w+$",
        Receive = @"\bcase\s+(?:\w+\.)*(?:PacketId|PacketType|Opcode|MsgId|ProtocolId)\.(?<key>\w+)",
    };

    // C# 폴더인지 볼 때 찾는 깊이와 파일 수 상한
    private const Int32 DetectScanDepth = 6;
    private const Int32 MaxDetectFiles = 20000;

    // C++ 소스가 없고 .csproj 나 .cs 가 있으면 C# 으로 본다
    public static bool IsCSharpFolder(string folder)
    {
        var root = Path.GetFullPath(folder);
        if (!Directory.Exists(root))
        {
            return false;
        }
        var hasCSharp = false;
        foreach (var f in SourceFiles.Enumerate(root, _ => true, maxDepth: DetectScanDepth).Take(MaxDetectFiles))
        {
            if (SourceFiles.IsCode(f) || f.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            hasCSharp |= f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || CSharpTraceAnalyzer.IsSource(f);
        }
        return hasCSharp;
    }

    private static bool HasTopLevelStatements(string file)
    {
        try
        {
            var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            return root is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax u &&
                   u.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>().Any();
        }
        catch (IOException)
        {
            return false;
        }
    }

    // Presets 배치: 앞 3개는 등록 코드를 직접 찾는 규칙, 4번째는 넓은 규칙(앞 규칙이 하나도 안 걸릴 때만 켬),
    // 그 뒤는 따로 켜는 규칙(시작·테스트)
    private const Int32 SpecificPresetCount = 3;
    private const Int32 BroadPresetIndex = SpecificPresetCount;
    private const Int32 IndependentPresetStart = BroadPresetIndex + 1;
    // 안내에 보이는 예시 수
    private const Int32 MaxSamples = 4;
    // 테스트 폴더를 찾는 깊이
    private const Int32 TestScanDepth = 3;

    public static TargetSuggestion Suggest(string folder, string? name = null)
    {
        var root = Path.GetFullPath(folder).TrimEnd('\\', '/');
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"폴더가 없음: {root}");
        }
        var notes = new List<string>();
        var config = NewConfig(root, name);
        ExcludeTestFolders(root, config, notes);
        notes.Add("C# 은 Roslyn 으로 .cs 파일만 해석합니다(빌드·NuGet 복원 없음). 패키지 안의 형식은 \"외부\"로 보입니다.");

        var files = SourcesInScope(root, config);
        if (files.Count == 0)
        {
            notes.Add("분석 범위에 .cs 가 없습니다. include/exclude 를 확인하세요.");
        }

        var presets = DetectPresets(root, files);
        var chosenPresets = ChoosePresets(presets);
        config.EntryPoints = chosenPresets.Select(d => d.Preset.ToRule()).ToList();
        if (chosenPresets.Count == 0)
        {
            notes.Add("진입점 모양을 찾지 못했습니다. targets/<이름>.json 의 entryPoints 에 정규식을 직접 적어야 합니다(`(?<method>..)` 필수).");
        }
        return new TargetSuggestion(config, presets, notes, files.Count);
    }

    private static TargetConfig NewConfig(string root, string? name) => new()
    {
        Name = TargetConfig.SanitizeName(name ?? Path.GetFileName(root)),
        Root = root,
        Language = "csharp",
        HideCallees = [@"(^|::)ILogger\w*::", @"(^|::)Log\w*$", @"^Microsoft::Extensions::Logging::"],
        Channels = [DefaultPacket()],
        ExcludePatterns = ["**/bin/**", "**/obj/**", "**/*.Designer.cs"],
    };

    // 이름이 ...Tests·tests·test 인 폴더(얕은 곳만)는 범위에서 뺀다
    private static void ExcludeTestFolders(string root, TargetConfig config, List<string> notes)
    {
        var tests = SourceFiles.Directories(root, maxDepth: TestScanDepth)
            .Select(d => Path.GetRelativePath(root, d).Replace('\\', '/'))
            .Where(d => d.Split('/')[^1].EndsWith("Tests", StringComparison.OrdinalIgnoreCase) ||
                   d.Split('/')[^1] is "tests" or "test")
            .ToList();
        foreach (var t in tests)
        {
            config.ExcludePatterns.Add(t + "/**");
        }
        if (tests.Count > 0)
        {
            notes.Add($"테스트 폴더 {tests.Count}개는 범위에서 뺍니다: {string.Join(", ", tests.Take(MaxSamples))}");
        }
    }

    private static List<string> SourcesInScope(string root, TargetConfig config)
    {
        var filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
        return SourceFiles.Enumerate(root, CSharpTraceAnalyzer.IsSource, config.ExcludePatterns)
            .Where(f => filter(Path.GetRelativePath(root, f).Replace('\\', '/')))
            .ToList();
    }

    // 미리 만든 규칙마다 걸리는 진입점 수와 예시
    private static List<DetectedPreset> DetectPresets(string root, List<string> files)
    {
        var rules = Presets.Select(p => p.ToRule()).ToList();
        var probe = new TargetConfig { Root = root, EntryPoints = rules, Channels = [] };
        var candidates = CSharpTraceAnalyzer.FindEntryPoints(probe, files);
        var presets = new List<DetectedPreset>();
        for (var i = 0; i < Presets.Length; i++)
        {
            var matches = candidates.Where(f => ReferenceEquals(f.Rule, rules[i])).ToList();
            var samples =
                matches.Select(f => f.ClassName is null ? f.Method : $"{f.ClassName}.{f.Method}").Distinct()
                    .Take(MaxSamples).ToList();
            var count = matches.Select(f => (f.ClassName, f.Method)).Distinct().Count();
            if (Presets[i].Name == CSharpTraceAnalyzer.StartRule)
            {
                // 최상위 문(top-level statements) 파일도 시작 지점이다(정규식으로는 못 찾아 구문으로 센다)
                var topLevelFiles =
                    files.Where(HasTopLevelStatements).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                        .ToList();
                count += topLevelFiles.Count;
                samples.AddRange(topLevelFiles.Take(MaxSamples - Math.Min(MaxSamples, samples.Count))
                    .Select(f => $"최상위 문({f})"));
            }
            presets.Add(new DetectedPreset(Presets[i], count, samples));
        }
        return presets;
    }

    // 등록 코드를 직접 찾는 규칙이 걸리면 그것들, 아니면 넓은 규칙. 시작·테스트 규칙은 걸리면 따로 켠다
    private static List<DetectedPreset> ChoosePresets(List<DetectedPreset> presets)
    {
        var specificPresets = presets.Take(SpecificPresetCount).Where(d => d.Matches > 0).ToList();
        var chosenPresets = specificPresets.Count > 0
            ? specificPresets
            : presets.Skip(BroadPresetIndex).Take(1).Where(d => d.Matches > 0).ToList();
        chosenPresets.AddRange(presets.Skip(IndependentPresetStart).Where(d => d.Matches > 0));
        foreach (var d in presets)
        {
            d.IsEnabled = chosenPresets.Contains(d);
        }
        return chosenPresets;
    }
}
