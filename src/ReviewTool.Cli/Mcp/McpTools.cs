using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Cli.Mcp;

// MCP 로 내보내는 조회 도구. 저장된 분석 결과(data/<대상>/trace.json)만 읽는다. 분석을 돌리거나 파일을 쓰지 않는다.
public sealed partial class McpTools(string targetsDirectory, string dataRoot)
{
    private readonly Dictionary<string, (DateTime Stamp, TraceGraph Graph, TraceIndex Index)> _loadedGraphs = [];

    private sealed record Tool(string Name, string Description, JsonObject SchemaFields, Func<JsonObject, string> Run);

    // get_flow 의 depth 기본값과 최대값
    private const Int32 DefaultFlowDepth = 4;
    private const Int32 MaxFlowDepth = 12;

    private IReadOnlyList<Tool> Tools => _tools ??=
    [
        new("list_targets", "분석 대상 목록과 각 대상의 분석 시각·규모·신선도(분석 뒤 코드가 바뀌었는지).",
            Schema(), _ => ListTargets()),
        new("get_entrypoints", "대상의 진입점 목록(종류: 패킷·메시지·시작·테스트·함수). filter 로 이름·그룹 일부, kind 로 종류를 걸러 낸다.",
            Schema(("target", "string", "대상 이름", true), ("filter", "string", "이름·그룹에 들어간 글자(선택)", false),
                   ("kind", "string", "종류(선택): packet·message·start·test·function 또는 패킷·메시지·시작·테스트·함수", false)),
            args => Entrypoints(Target(args), Opt(args, "filter"), Opt(args, "kind"))),
        new("find_functions", "함수 이름(일부 가능)으로 함수 id 를 찾는다. 다른 도구의 function 인자에 id 나 이름을 넣는다.",
            Schema(("target", "string", "대상 이름", true), ("query", "string", "함수 이름 또는 일부", true)),
            args => Find(Target(args), Req(args, "query"))),
        new("get_flow", "함수(보통 진입점)에서 시작하는 호출 트리. 추정 연결·멈춘 이유·구현 후보를 표시한다.",
            Schema(("target", "string", "대상 이름", true), ("function", "string", "함수 id 또는 이름", true),
                   ("depth", "integer", "펼칠 깊이(기본 4, 최대 12)", false)),
            args => Flow(Target(args), Req(args, "function"),
                         Math.Clamp(Int(args, "depth") ?? DefaultFlowDepth, 1, MaxFlowDepth))),
        new("get_source", "함수 하나의 코드(줄 번호, 줄마다 부르는 함수 표시)와 이 함수를 부르는 곳.",
            Schema(("target", "string", "대상 이름", true), ("function", "string", "함수 id 또는 이름", true)),
            args => Source(Target(args), Req(args, "function"))),
        new("get_flow_context", "진입점 → … → 함수 경로 전체를 Markdown 으로(각 함수 코드, 호출 근거 파일:줄, 못 본 것). " +
                                "entry 를 주지 않으면 이 함수에 닿는 가장 짧은 진입점 경로를 쓴다.",
            Schema(("target", "string", "대상 이름", true), ("function", "string", "끝 함수 id 또는 이름", true),
                   ("entry", "string", "시작 진입점 함수 id 또는 이름(선택)", false),
                   ("include_code", "boolean", "코드 본문 포함(기본 true)", false)),
            args => FlowContextText(Target(args), Req(args, "function"), Opt(args, "entry"),
                                    Bool(args, "include_code") ?? true)),
        new("get_impact", "이 함수를 바꾸면 영향받는 진입점(패킷)과 각 대표 경로. 호출자를 거슬러 올라간다.",
            Schema(("target", "string", "대상 이름", true), ("function", "string", "함수 id 또는 이름", true)),
            args => Impact(Target(args), Req(args, "function"))),
        new("compare", "기준 분석(수정 전)과 지금 분석의 구조 차이: 진입점·함수(본문/시그니처/추가/삭제)·호출 변화.",
            Schema(("target", "string", "대상 이름", true),
                   ("baseline", "string", "기준 id(기본 previous = 직전 분석). list_targets 에 기준 목록이 나온다", false)),
            args => Compare(Target(args), Opt(args, "baseline") ?? SnapshotStore.PreviousId)),
        new("get_journey", "패킷 여정: 이 진입점에 패킷이 오기까지(보낸 프로세스·함수·줄)와 여기서 보내는 패킷이 어느 프로세스의 어느 핸들러로 가는지. " +
                           "보낸 곳(SendPacket(X))과 X 를 받는 곳을 이름으로 잇는다(추정).",
            Schema(("target", "string", "대상 이름", true), ("entry", "string", "진입점 표시 이름(C2ZMove 등)·함수 id·함수 이름", true)),
            args => JourneyText(Target(args), Req(args, "entry"))),
        new("get_flow_summary", "흐름 요약: 진입점에서 소스 순서대로 내려가며 표시(설정·스레드·등록·네트워크·DB·캐시·작업 단위)가 붙은 호출만. " +
                                "main 이면 시작 순서, 패킷 핸들러면 DB·캐시 접근 순서.",
            Schema(("target", "string", "대상 이름", true), ("entry", "string", "진입점 표시 이름·함수 id·함수 이름", true),
                   ("tag", "string", "이 표시만(선택)", false)),
            args => SummaryText(Target(args), Req(args, "entry"), Opt(args, "tag"))),
        new("get_system_map", "전체 흐름도: 프로세스별 클래스와 클래스 사이 호출 수, 프로세스를 넘는 패킷.",
            Schema(("target", "string", "대상 이름", true)),
            args => MapText(Target(args))),
        new("get_class", "클래스 선언: 파일:줄, 부모, 멤버(필드·메서드), 이 클래스의 분석된 함수.",
            Schema(("target", "string", "대상 이름", true), ("name", "string", "클래스 이름(일부 가능)", true)),
            args => ClassText(Target(args), Req(args, "name"))),
        new("get_checks", "점검 규칙(대상 설정 checks): 규칙마다 상태(돌았음·꺼짐·오류)와 지적. 지적마다 근거 파일:줄, 확실도(높음·보통·낮음)와 그 이유, " +
                          "진입점에서의 경로. 락 안 I/O, 작업 단위·레인 밖 접근, 차감 뒤 지급, 금지된 의존 같은 규칙이다(이름·소스 텍스트 추정).",
            Schema(("target", "string", "대상 이름", true), ("rule", "string", "이 규칙 이름만(선택)", false),
                   ("entry", "string", "이 진입점 경로에 걸친 지적만(선택). 표시 이름·함수 id·함수 이름", false)),
            args => ChecksText(Req(args, "target"), Target(args), Opt(args, "rule"), Opt(args, "entry"))),
        new("get_review", "사람의 검토 기록: 함수마다 확인·보류·메모와, 표시 뒤 본문이 바뀌어 다시 봐야 하는 함수. " +
                          "entry 를 주면 그 진입점에서 닿는 함수 중 아직 확인하지 않은 것(검토 남은 곳)을 보여 준다.",
            Schema(("target", "string", "대상 이름", true), ("entry", "string", "진입점 표시 이름·함수 id·함수 이름(선택)", false)),
            args => ReviewText(Req(args, "target"), Target(args), Opt(args, "entry"))),
    ];

    private IReadOnlyList<Tool>? _tools;

    public JsonArray List()
    {
        var toolEntries = new JsonArray();
        foreach (var t in Tools)
        {
            toolEntries.Add(new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = t.SchemaFields.DeepClone(),
                ["annotations"] = new JsonObject { ["readOnlyHint"] = true },
            });
        }
        return toolEntries;
    }

    public string Call(string name, JsonObject args)
    {
        var tool = Tools.FirstOrDefault(t => t.Name == name) ?? throw new ToolException($"없는 도구: {name}");
        return tool.Run(args);
    }
}
