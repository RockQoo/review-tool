using ReviewTool.Core;

namespace ReviewTool.Tests;

// 4단계: 점검 규칙(Checks). 그래프를 손으로 만들어 규칙 종류마다 걸리는 것·안 걸리는 것을 본다.
public partial class CheckTests
{
    private sealed class G
    {
        public TraceGraph Graph { get; } = new();

        public G Node(string id, string name, string file, Int32 start, string code, NodeKind kind = NodeKind.Method)
        {
            var lines = code.Split('\n');
            Graph.Nodes[id] = new TraceNode
            {
                Id = id,
                Name = name,
                File = file,
                StartLine = start,
                EndLine = start + lines.Length - 1,
                Kind = kind,
                Code = code,
            };
            return this;
        }

        public G Ext(string id, string name)
        {
            Graph.Nodes[id] = new TraceNode { Id = id, Name = name, Kind = NodeKind.External };
            return this;
        }

        public G Call(string from, string to, Int32 line, string resolution = "Static")
        {
            Graph.Edges.Add(new TraceEdge
            {
                From = from,
                To = to,
                Resolution = resolution,
                CallSites = [new SourceRef
                {
                    File = Graph.Nodes[from].File,
                    Line = line,
                    Column = ColumnOf(from, to, line)
                }],
            });
            return this;
        }

        // 한 선에 호출 위치 여러 개(같은 함수를 여러 번 부름). (줄, 열)
        public G Sites(string from, string to, params (Int32 Line, Int32 Column)[] sites)
        {
            Graph.Edges.Add(new TraceEdge
            {
                From = from,
                To = to,
                CallSites = [.. sites.Select(
                    s => new SourceRef { File = Graph.Nodes[from].File, Line = s.Line, Column = s.Column })],
            });
            return this;
        }

        // 실제 색인처럼 호출 위치 열 =그 줄에서 부르는 함수 이름이 시작하는 곳(0부터). 못 찾으면 첫 글자.
        private Int32 ColumnOf(string from, string to, Int32 line)
        {
            var node = Graph.Nodes[from];
            var lines = node.Code.Split('\n');
            var text = line - node.StartLine is var i && i >= 0 && i < lines.Length ? lines[i] : "";
            var at = text.IndexOf(Graph.Nodes[to].Name.Split("::")[^1] + "(", StringComparison.Ordinal);
            return at >= 0 ? at : text.Length - text.TrimStart().Length;
        }

        public G Entry(string id, string label)
        {
            Graph.EntryPoints.Add(new EntryPoint { NodeId = id, Label = label, Group = "S / X", Detector = "패킷" });
            return this;
        }

        public Checks.Report Run(CheckRule rule, Func<string, string[]?>? read = null) =>
            Checks.Run([rule], Graph, new TraceIndex(Graph), read ?? (_ => null));
    }

    private static CheckRule Rule(string kind) => CheckRule.Defaults().First(r => r.Kind == kind) is var r
        ? new CheckRule
        {
            Name = r.Name,
            Kind = r.Kind,
            IsEnabled = true,
            ScopeOpen = r.ScopeOpen,
            ScopeClose = r.ScopeClose,
            Forbid = r.Forbid,
            ForbidTags = [.. r.ForbidTags],
            Subject = r.Subject,
            Within = r.Within,
            WithinEdges = [.. r.WithinEdges],
            First = r.First,
            Then = r.Then,
            Unless = r.Unless,
            FromPatterns = [.. r.FromPatterns],
            ToPatterns = [.. r.ToPatterns],
        }
        : throw new InvalidOperationException();

    [Fact]
    public void 꺼진_규칙과_잘못된_규칙은_돌지_않고_이유를_남긴다()
    {
        var g = new G().Node("A", "X::Y", "a.cpp", 1, "void Y() {}");
        var off = Rule(Checks.Order);
        off.IsEnabled = false;
        var bad = Rule(Checks.ForbidInScope);
        bad.ScopeOpen = "(";
        var unknown = new CheckRule { Name = "?", Kind = "nope" };

        var report = Checks.Run([off, bad, unknown], g.Graph, new TraceIndex(g.Graph), _ => null);

        Assert.Equal([RuleState.Off, RuleState.Error, RuleState.Error], report.Runs.Select(r => r.State));
        Assert.Contains("scopeOpen 정규식 오류", report.Runs[1].Note);
        Assert.Contains("모르는 종류", report.Runs[2].Note);
        var text = Checks.ToText(g.Graph, report, "t");
        Assert.Contains("| 꺼짐 |", text);
        Assert.Contains("증명하지 않는 것", text);
    }

    [Fact]
    public void 기본_규칙은_락_I_O만_켜져_있다()
    {
        var defaults = CheckRule.Defaults();
        Assert.Equal([Checks.ForbidInScope], defaults.Where(r => r.IsEnabled).Select(r => r.Kind));
        Assert.Equal(4, defaults.Select(r => r.Kind).Distinct().Count());
    }

    [Fact]
    public void 점검_규칙만_바꾸면_설정_지문은_그대로다()
    {
        var config = new TargetConfig { Name = "t", Root = "C:/x" };
        var before = config.ContentHash();
        config.Checks[0].IsEnabled = false;
        config.Checks.Add(new CheckRule { Name = "새 규칙" });
        Assert.Equal(before, config.ContentHash());
        config.MaxDepth++;
        Assert.NotEqual(before, config.ContentHash());
    }

    [Fact]
    public void 주석과_문자열_안은_비우고_위치는_그대로다()
    {
        var cleanLines =
            CodeText.Clean(["a(\"lock()\"); // b.lock()", "/* x.lock() */ c.lock(); '}'", "/* a", "b */ d"]);
        Assert.Equal(["a(\"      \");" + new string(' ', 12), new string(' ', 14) + " c.lock(); ' '", "    ", "     d"],
                     cleanLines);
    }
}
