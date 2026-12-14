using System.Xml.Linq;
using ReviewTool.Core;

namespace ReviewTool.Cpp;

// vcxproj 읽기: 소스 목록, include 폴더, define, C++ 표준, 경로 매크로.
public static partial class CompileDatabase
{
    internal sealed class VcxprojInfo
    {
        public List<string> Sources { get; } = [];
        public List<string> IncludeDirs { get; } = [];
        public List<string> Defines { get; } = [];
        public string? Standard { get; set; }

        public static VcxprojInfo Read(string projectPath, TargetConfig config, List<string> diagnostics)
        {
            var info = new VcxprojInfo();
            var doc = XDocument.Load(projectPath);
            var ns = doc.Root!.Name.Namespace;
            var projectDir = Path.GetDirectoryName(projectPath)! + Path.DirectorySeparatorChar;
            var macros = BuildMacros(projectPath, projectDir, config);
            info.ReadSources(doc, projectDir, macros);

            // 구성이 여럿이면 Debug|x64 를 우선, 없으면 첫 번째.
            var groups = doc.Descendants(ns + "ItemDefinitionGroup").ToList();
            var group = groups.FirstOrDefault(g => (g.Attribute("Condition")?.Value ?? "").Contains("Debug|x64"))
                        ?? groups.FirstOrDefault();
            var cl = group?.Element(ns + "ClCompile");
            if (cl is not null)
            {
                info.ReadCompileSettings(cl, projectPath, projectDir, macros, diagnostics);
            }
            return info;
        }

        // ClCompile 항목(와일드카드 제외) 중 실제로 있는 파일을 소스로 넣는다.
        private void ReadSources(XDocument doc, string projectDir, Dictionary<string, string> macros)
        {
            var ns = doc.Root!.Name.Namespace;
            foreach (var item in doc.Descendants(ns + "ClCompile").Where(e => e.Attribute("Include") is not null))
            {
                var include = item.Attribute("Include")!.Value;
                if (include.Contains('*'))
                {
                    continue;
                }
                var full = Path.GetFullPath(Expand(include, macros), projectDir);
                if (File.Exists(full))
                {
                    Sources.Add(full);
                }
            }
        }

        // 고른 구성의 ClCompile 설정에서 include 폴더·define·C++ 표준을 읽는다.
        private void ReadCompileSettings(XElement cl, string projectPath, string projectDir,
                                         Dictionary<string, string> macros, List<string> diagnostics)
        {
            var ns = cl.Name.Namespace;
            foreach (var dir in Split(cl.Element(ns + "AdditionalIncludeDirectories")?.Value))
            {
                var expanded = Expand(dir, macros);
                if (expanded.Contains("$("))
                {
                    diagnostics.Add($"{Path.GetFileName(projectPath)}: 풀지 못한 매크로라 include 에서 뺌: {dir}");
                    continue;
                }
                IncludeDirs.Add(Path.GetFullPath(expanded, projectDir));
            }
            Defines.AddRange(Split(cl.Element(ns + "PreprocessorDefinitions")?.Value));
            Standard = cl.Element(ns + "LanguageStandard")?.Value switch
            {
                "stdcpp14" => "c++14",
                "stdcpp17" => "c++17",
                "stdcpp20" => "c++20",
                "stdcpp23" => "c++23",
                "stdcpplatest" => "c++2c",
                _ => null,
            };
        }

        private static IEnumerable<string> Split(string? value) =>
            (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(v => !v.StartsWith("%(", StringComparison.Ordinal));

        private static Dictionary<string, string> BuildMacros(string projectPath, string projectDir,
                                                              TargetConfig config)
        {
            var macros = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ProjectDir"] = projectDir,
                ["ProjectName"] = Path.GetFileNameWithoutExtension(projectPath),
                ["SolutionDir"] = config.Root + Path.DirectorySeparatorChar,
            };

            // Directory.Build.props 의 단순 속성(경로 계산)만 흉내 낸다. 위로 올라가며 가장 가까운 것 하나.
            if (NearestDirectoryBuildProps(projectDir, config.Root) is { } props)
            {
                ReadPropsMacros(props, macros);
            }

            foreach (var (k, v) in config.Cpp.Macros)
            {
                macros[k] = Path.GetFullPath(v, config.Root);
            }
            return macros;
        }

        // 프로젝트 폴더부터 루트까지 올라가며 처음 만나는 Directory.Build.props. 없으면 null.
        private static string? NearestDirectoryBuildProps(string projectDir, string root)
        {
            for (var dir = new DirectoryInfo(projectDir); dir is not null; dir = dir.Parent)
            {
                var props = Path.Combine(dir.FullName, "Directory.Build.props");
                if (File.Exists(props))
                {
                    return props;
                }
                if (string.Equals(dir.FullName.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'),
                                  StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }
            return null;
        }

        private static void ReadPropsMacros(string propsPath, Dictionary<string, string> macros)
        {
            var doc = XDocument.Load(propsPath);
            var propsDir = Path.GetDirectoryName(propsPath)! + Path.DirectorySeparatorChar;
            foreach (var group in doc.Root!.Elements().Where(e => e.Name.LocalName == "PropertyGroup"))
            {
                foreach (var prop in group.Elements())
                {
                    var value = prop.Value.Trim().Replace("$(MSBuildThisFileDirectory)", propsDir);
                    value = NormalizeDirectoryCall().Replace(value, m => m.Groups[1].Value);
                    if (!value.Contains("$(") && value.Length > 0)
                    {
                        macros.TryAdd(prop.Name.LocalName, value);
                    }
                }
            }
        }

        private static string Expand(string value, Dictionary<string, string> macros) =>
            MacroRef().Replace(value, m => macros.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);
    }
}
