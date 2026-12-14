using System.Text;
using ReviewTool.Core;

namespace ReviewTool.Cli.Mcp;

// 구조 조회 도구(get_system_map, get_class)
public sealed partial class McpTools
{
    // 클래스 사이 호출을 보이는 수(많은 순)
    private const Int32 MaxClassLinksShown = 100;

    private static string MapText((TraceGraph G, TraceIndex I) t)
    {
        var map = SystemMap.Build(t.G, t.I);
        var sb = new StringBuilder("# 전체 흐름도\n\n");
        foreach (var p in map.Processes)
        {
            sb.Append("## ").Append(ProcessMap.Display(p)).Append('\n');
            foreach (var c in map.Classes.Where(c => c.Process == p))
            {
                sb.Append("- ").Append(c.Id).Append("  함수 ").Append(c.Functions)
                    .Append(c.Entries > 0 ? $", 진입점 {c.Entries}" : "").Append('\n');
            }
            sb.Append('\n');
        }
        AppendMapLinks(sb, map);
        return sb.ToString();
    }

    // 프로세스를 넘는 패킷과 클래스 사이 호출(많은 순)
    private static void AppendMapLinks(StringBuilder sb, SystemMap.Result map)
    {
        var packets = map.Links.Where(l => l.Kind == "packet").ToList();
        sb.Append("## 프로세스를 넘는 패킷 ").Append(packets.Count).Append("개\n");
        foreach (var l in packets)
        {
            sb.Append("- ").Append(l.From).Append(" → ").Append(l.To).Append(": ").Append(string.Join(", ", l.Keys))
                .Append('\n');
        }
        var calls = map.Links.Where(l => l.Kind != "packet").OrderByDescending(l => l.Count).Take(MaxClassLinksShown)
            .ToList();
        sb.Append("\n## 클래스 사이 호출 (많은 순, 최대 100)\n");
        foreach (var l in calls)
        {
            sb.Append("- ").Append(l.From).Append(" → ").Append(l.To).Append("  ").Append(l.Count).Append('곳')
              .Append(l.Kind == "guess" ? " (추정 연결)" : "").Append('\n');
        }
    }

    // 이름 일부로 찾은 클래스 후보 수
    private const Int32 MaxClassMatches = 20;

    private static string ClassText((TraceGraph G, TraceIndex I) t, string name)
    {
        if (t.G.Types.Count == 0)
        {
            throw new ToolException("이 분석 결과에는 클래스 정보가 없습니다. 재분석하면 생깁니다.");
        }
        var matchedTypes = MatchTypes(t.G, name.Trim());
        if (matchedTypes.Count != 1)
        {
            return matchedTypes.Count == 0 ? "찾지 못했습니다. (흐름에 나온 클래스만 있습니다)"
                : "여러 개입니다:\n" + string.Join('\n', matchedTypes.Select(x => $"- {x.Name}  {x.File}:{x.Line}"));
        }
        return ClassDetail(t.G, matchedTypes[0]);
    }

    // 이름이 정확히 같은 클래스, 없으면 이름 끝이나 일부가 맞는 후보
    private static List<TypeInfo> MatchTypes(TraceGraph g, string q)
    {
        var matchedTypes = g.Types.Where(x => x.Name == q).ToList();
        if (matchedTypes.Count == 0)
        {
            matchedTypes = g.Types.Where(x => x.Name.EndsWith("::" + q, StringComparison.Ordinal) ||
                                         x.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Take(MaxClassMatches).ToList();
        }
        return matchedTypes;
    }

    private static string ClassDetail(TraceGraph g, TypeInfo type)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(type.Kind).Append(' ').Append(type.Name).Append("  (").Append(type.File).Append(':')
            .Append(type.Line).Append(")\n");
        if (type.Bases.Count > 0)
        {
            sb.Append("부모: ").Append(string.Join(", ", type.Bases)).Append('\n');
        }
        var children = g.Types.Where(x => x.Bases.Contains(type.Name.Split("::")[^1])).Select(x => x.Name).ToList();
        if (children.Count > 0)
        {
            sb.Append("자식: ").Append(string.Join(", ", children)).Append('\n');
        }
        sb.Append("\n## 멤버\n");
        foreach (var m in type.Members)
        {
            sb.Append("- ").Append(m.Kind == "field" ? "필드 " : m.Kind == "ctor" ? "생성자 " : "메서드 ")
              .Append(m.Name).Append(m.Detail.Length > 0 ? "  : " + m.Detail : "").Append('\n');
        }
        var functions =
            g.Nodes.Values.Where(n => SystemMap.ClassOf(n) == type.Name).OrderBy(n => n.StartLine).ToList();
        sb.Append("\n## 분석된 함수 ").Append(functions.Count).Append("개\n");
        foreach (var f in functions)
        {
            sb.Append("- ").Append(f.Name).Append("  ").Append(f.File).Append(':').Append(f.StartLine).Append("  id=")
                .Append(f.Id).Append('\n');
        }
        return sb.ToString();
    }
}
