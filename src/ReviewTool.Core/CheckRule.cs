using System.Text.Json.Serialization;

namespace ReviewTool.Core;

// 점검 규칙 하나. 종류(kind)마다 쓰는 칸이 다르다. 정규식은 함수 한정 이름(Ns::Class::Method)이나 본문 줄에 건다.
//  forbidInScope : 본문에서 scopeOpen 이 걸린 줄부터 그 블록 끝(또는 scopeClose)까지 forbid 에 맞는 호출이 있으면 지적
//                  (예: 락 안에서 I/O). depth 단계 아래 함수까지 본다.
//  requireWithin : 진입점에서 subject 함수까지 within 함수(또는 withinEdges 연결, withinEntry 진입점)를 거치지 않고 닿는 경로
//                  (예: 작업 단위 밖 모델 변경, 레인 밖 게임 상태 접근)
//  order         : 한 흐름에서 first 를 부른 뒤 then 을 부르는데 unless 가 흐름 어디에도 없음(예: 재화 차감 뒤 지급, 되돌리기 없음)
//  dependency    : from 파일(glob)의 함수가 to 파일의 함수를 부르거나 #include 함(예: 공용 라이브러리 → 콘텐츠)
public sealed class CheckRule
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    [JsonPropertyName("enabled")]
    public bool IsEnabled { get; set; } = true;
    public string Description { get; set; } = "";

    // forbidInScope
    public string ScopeOpen { get; set; } = "";
    public string ScopeClose { get; set; } = "";
    // "block"(여는 줄이 있는 블록 끝까지) 또는 "statement"(그 문장만: ref.Write()->Foo() 같은 임시 잠금)
    public string Scope { get; set; } = "block";
    public string Forbid { get; set; } = "";
    public List<string> ForbidTags { get; set; } = [];
    public Int32 Depth { get; set; } = 2;

    // requireWithin
    public string Subject { get; set; } = "";
    public string Within { get; set; } = "";
    // 진입점 표시 이름·묶음·찾은 규칙 이름에 건다
    public string WithinEntry { get; set; } = "";
    // 이 연결(Message, Registration)을 지나면 안으로 들어간 것
    public List<string> WithinEdges { get; set; } = [];

    // order
    public string First { get; set; } = "";
    public string Then { get; set; } = "";
    public string Unless { get; set; } = "";

    // dependency
    [JsonPropertyName("from")]
    public List<string> FromPatterns { get; set; } = [];
    [JsonPropertyName("to")]
    public List<string> ToPatterns { get; set; } = [];

    public static List<CheckRule> Defaults() =>
    [
        LockIoRule(),
        DeductThenGiveRule(),
        UnitOfWorkRule(),
        LaneStateRule(),
        CommonDependsOnContentRule(),
    ];

    private static CheckRule LockIoRule() => new()
    {
        Name = "락 안에서 I/O",
        Kind = Checks.ForbidInScope,
        Description = "뮤텍스를 잡은 채 네트워크·파일·DB·대기를 하면 다른 스레드가 그만큼 멈춥니다.",
        // m.lock(); 은 문장 맨 앞일 때만(if (auto s = weak.lock()) 같은 weak_ptr 는 잠금이 아니다). C# 은 lock (x) { } 문.
        ScopeOpen = @"\b(?:std::)?(?:lock_guard|unique_lock|scoped_lock|shared_lock)\b" +
            @"|^\s*(?:[\w\[\]]+(?:\.|->))+lock\s*\(\s*\)\s*;|^\s*lock\s*\(",
        ScopeClose = @"\.unlock\s*\(\s*\)",
        Forbid = @"(?i)(^|::)(send\w*|async_\w+|write\w*|read\w*|recv\w*|query\w*|execute\w*" +
            @"|connect\w*|flush\w*|fopen|fwrite|fread|fprintf|sleep\w*|wait\w*)$",
        ForbidTags = ["DB", "네트워크"],
    };

    private static CheckRule DeductThenGiveRule() => new()
    {
        Name = "차감 뒤 지급(되돌리기 없음)",
        Kind = Checks.Order,
        IsEnabled = false,
        Description = "재화를 먼저 빼고 보상을 주는데, 지급이 실패했을 때 되돌리는 호출이 흐름에 없으면 재화만 사라집니다.",
        First = @"(?i)(^|::)\w*(consume|deduct|spend|subtract|withdraw|pay)\w*$",
        Then = @"(?i)(^|::)\w*(give|grant|reward|deposit|additem|addgold|addmoney)\w*$",
        Unless = @"(?i)rollback|refund|restore|revert|compensat|transaction|unitofwork",
    };

    private static CheckRule UnitOfWorkRule() => new()
    {
        Name = "작업 단위 밖 모델 변경",
        Kind = Checks.RequireWithin,
        IsEnabled = false,
        Description = "모델(저장 대상)을 바꾸는 함수는 작업 단위(UnitOfWork·트랜잭션)를 거쳐서만 불려야 합니다.",
        Subject = @"(?i)model\w*::(set|update|add|remove|delete)\w*$",
        Within = @"(?i)unitofwork|transaction",
    };

    private static CheckRule LaneStateRule() => new()
    {
        Name = "레인 밖 게임 상태 접근",
        Kind = Checks.RequireWithin,
        IsEnabled = false,
        Description = "게임 상태는 레인(전용 스레드)에서만 바꿔야 합니다. 메시지 연결을 지나면 레인 안으로 봅니다.",
        Subject = @"(?i)(world|zone|game)state::\w+$",
        Within = @"(?i)lane|strand",
        WithinEdges = ["Message"],
    };

    private static CheckRule CommonDependsOnContentRule() => new()
    {
        Name = "공용 코드가 콘텐츠에 의존",
        Kind = Checks.Dependency,
        IsEnabled = false,
        Description = "공용 라이브러리는 콘텐츠(게임 규칙) 코드를 부르거나 포함하면 안 됩니다.",
        FromPatterns = ["**/Common/**", "**/Core/**"],
        ToPatterns = ["**/Content/**", "**/Contents/**"],
    };
}

public enum Certainty
{
    High,
    Medium,
    Low,
}

public enum RuleState
{
    Ran,
    Off,
    Error,
}
