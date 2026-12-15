# 대상 설정

대상 추가 방법, 대상 설정(targets/<이름>.json) 키, 점검 규칙이다.

## 대상 추가

폴더만 고르면 설정(`targets/<이름>.json`)을 자동으로 만든다. 이 파일은 내 PC 경로가 들어 있어 git 에 올리지 않는다.

- 화면: 상단 **＋ 대상 추가** → 폴더 고르기 → 제안 확인 → **저장하고 분석**
- 명령줄: `dotnet run --project src/ReviewTool.Cli -- init <분석할 폴더> [--name 이름]`

원본 저장소에는 아무것도 쓰지 않는다(clangd 설정과 색인 캐시도 `data/<이름>/clangd/` 에 생긴다).
폴더에 C++ 소스(.cpp/.h, .vcxproj)가 없고 .csproj·.cs 가 있으면 C# 대상(`"language": "csharp"`)으로 만든다.
C# 진입점 규칙: 메서드 등록(`Register(PacketId.X, HandleX)`), 핸들러 특성(`[PacketHandler]`), API 컨트롤러 액션(`[HttpPost]`),
Handle* 메서드, 시작 함수(`static void Main`, 최상위 문). 패킷 통로 기본값은 C# 모양(`PacketId.X`, `case PacketId.X`)이다.
자동 감지가 틀리면 json 을 직접 고친다.

| 키 | 뜻 |
|---|---|
| `root` | 분석할 저장소 폴더 |
| `include` / `exclude` | 분석 범위(glob). 범위 밖 함수는 "외부"로 표시하고 들어가지 않는다 |
| `entryPoints[].pattern` | 진입점을 찾는 정규식. `(?<method>..)` 필수, `(?<class>..)` 권장 |
| `entryPoints[].kind` | 진입점 종류(화면 필터): `packet`·`message`·`start`·`test`·`function`(한글 패킷·메시지·시작·테스트·함수도 됨). 비우면 규칙 이름으로 추정 |
| `entryPoints[].macro` | `true`: 매크로가 만드는 함수(gtest `TEST` 등). 노드를 소스에서 만들고 본문의 호출 위치마다 정의를 따라간다 |
| `hideCallees` | 로그처럼 잡음인 함수(정규식). 보이되 안으로 들어가지 않는다 |
| `cpp.compileFrom` | `vcxproj`(프로젝트 파일에서 include·define 읽기) 또는 `flags` |
| `channels` | 메시지 통로. `send`(보내는 호출), `key`(문장에서 이름 뽑기, `(?<key>..)`), `keyName`(이름 모양), `receive`(본문의 받는 곳, case 등), `register`(핸들러 등록, `key`·`method`·`class` → 진입점이 됨), `crossProcess`(true = 다른 프로세스로 가는 패킷, false = 같은 프로세스 안 메시지). 기본값은 흔한 패킷 모양 하나 |
| `tags` | 함수 이름 규칙(정규식)으로 붙이는 표시. 흐름 요약에 쓴다. 기본값: 설정·스레드·등록·네트워크·DB·캐시·작업 단위 |

프로세스는 진입점 파일에서 가장 가까운 빌드 프로젝트 폴더(`.vcxproj`·`CMakeLists.txt`)로 정한다. 프로젝트 폴더가 없으면 진입점 파일들의 공통 폴더 아래 첫 폴더.

같은 프로세스 안 메시지 예(레인):

```json
"channels": [
  { "name": "패킷", "crossProcess": true, "send": "\\bSend\\w*\\s*\\(", "key": "\\bPacketId::(?<key>\\w+)", "keyName": "^[A-Z][A-Za-z0-9]?2[A-Z]\\w+$",
    "receive": "\\bcase\\s+(?:\\w+::)*PacketId::(?<key>\\w+)" },
  { "name": "레인 메시지", "crossProcess": false, "send": "\\bPushMsg\\b", "key": "\\b(?<key>E\\w+Msg::\\w+)",
    "register": "\\bRegist\\(\\s*(?<key>E\\w+Msg::\\w+)\\s*,\\s*&(?<class>\\w+)::(?<method>\\w+)" }
]
```

### 점검 규칙(`checks`)

규칙은 종류(`kind`) 넷 중 하나다. 정규식은 함수 한정 이름(`Ns::Class::Method`)에 건다(`scopeOpen`·`scopeClose` 만 본문 줄).
점검은 저장된 분석 결과로 그때그때 돌기 때문에 규칙을 고친 뒤 **재분석 없이** 화면의 "다시 점검"만 누르면 된다(설정 지문에도 넣지 않는다).

| `kind` | 걸리는 것 | 쓰는 키 |
|---|---|---|
| `forbidInScope` | 본문에서 `scopeOpen` 줄부터 그 블록 끝(또는 `scopeClose`)까지 `forbid` 함수·`forbidTags` 표시를 부름. `depth` 단계 아래 함수까지 본다. `scope: "statement"` 면 그 문장만(`ref.Write()->Foo()` 같은 임시 잠금) | `scopeOpen`, `scopeClose`, `scope`, `forbid`, `forbidTags`, `depth` |
| `requireWithin` | 진입점에서 `subject` 함수까지 `within` 함수를 거치지 않고 닿음. `withinEdges`(예: `["Message"]`)를 지나면 안으로 들어간 것, `withinEntry` 에 맞는 진입점(표시 이름·묶음·찾은 규칙 이름)은 처음부터 안 | `subject`, `within`, `withinEdges`, `withinEntry` |
| `order` | 한 흐름(소스 순서)에서 `first` 뒤에 `then` 을 부르는데 `unless` 가 흐름 어디에도 없음 | `first`, `then`, `unless` |
| `dependency` | `from` 파일(glob)의 함수가 `to` 파일 함수를 부르거나 `#include` 함 | `from`, `to` |

기본값은 범용 규칙 5개이고 **락 안 I/O 만 켜져 있다**. 나머지는 이름이 대상마다 달라 `"enabled": true` 와 정규식을 맞춰 켠다.
`checks` 를 json 에 적으면 기본값을 대신한다(쓰려는 규칙을 모두 적는다).

```json
"checks": [
  { "name": "레인 밖에서 존 상태 변경", "kind": "requireWithin",
    "subject": "(?:^|::)(?:UnitContainer|Zone)::(?:Add|Remove)\\w*$",
    "withinEntry": "^(레인 메시지|멤버 함수 등록)$", "withinEdges": ["Message"] },
  { "name": "Core 가 서버에 의존", "kind": "dependency", "from": ["Server/Core/**"], "to": ["Server/*Server/**"] }
]
```

확실도: **높음** = 정적 호출·`#include` 가 그 자리에 직접 있음, **보통** = 아래 함수 안에서·이름 표시로·소스 순서로 판단,
**낮음** = 추정 연결(등록·메시지)을 지남. 어느 것이든 이름 규칙에 기댄 추정이라 지적은 "볼 곳"이지 판정이 아니다.
