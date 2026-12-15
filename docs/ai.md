# AI 연동

화면에서 AI에게 묻는 방법과 MCP 도구다.

## AI 연동

**화면에서 질문**: 코드 스택 위 **AI 에게 질문** → AI 고르기 → 질문 → **보내기**. `claude` 또는 `codex` CLI 가 PATH 에 있으면 나온다.
보내기를 누를 때만 실행되고, 보내는 것은 그 흐름의 문맥과 질문뿐이다. AI 는 대상 폴더를 작업 폴더로 받아 **읽기만** 한다
(Claude: Read·Grep·Glob 도구만, 사용자 MCP 서버 없음 / Codex: read-only 샌드박스).

**MCP 로 연결**: 먼저 `dotnet build ReviewTool.slnx` 한 번. 그다음 쓰는 도구에 등록한다(경로는 내 PC 의 저장소 위치).

```powershell
claude mcp add review-tool -- dotnet <저장소>\src\ReviewTool.Cli\bin\Debug\net10.0\ReviewTool.Cli.dll mcp
codex mcp add review-tool -- dotnet <저장소>\src\ReviewTool.Cli\bin\Debug\net10.0\ReviewTool.Cli.dll mcp
```

| 도구 | 하는 일 |
|---|---|
| `list_targets` | 대상 목록, 분석 시각·규모, 신선도, 비교 기준 |
| `get_entrypoints` | 진입점(패킷 핸들러)과 함수 id |
| `find_functions` | 이름으로 함수 id 찾기 |
| `get_flow` | 호출 트리 (추정 연결·멈춘 이유 표시) |
| `get_source` | 함수 코드(줄 번호, 줄마다 부르는 함수)와 부르는 곳 |
| `get_flow_context` | 진입점 → 함수 경로 전체를 Markdown 으로 (화면의 문맥 복사와 같음) |
| `get_impact` | 바꾸면 영향받는 진입점과 경로 |
| `compare` | 기준(수정 전)과 지금 분석의 구조 차이 |
| `get_journey` | 패킷 여정: 오기까지와 나가는 곳(프로세스·함수·줄) |
| `get_flow_summary` | 흐름 요약: 표시(DB·캐시·스레드 등)가 붙은 호출을 순서대로 |
| `get_system_map` | 프로세스별 클래스, 클래스 사이 호출, 프로세스를 넘는 패킷 |
| `get_class` | 클래스 선언: 부모·자식, 멤버, 분석된 함수 |
| `get_review` | 사람의 검토 기록(확인·보류·메모·다시 봐야 함). 진입점을 주면 아직 확인하지 않은 함수 |
| `get_checks` | 점검 규칙: 규칙마다 상태(돌았음·꺼짐·오류)와 지적(근거 파일:줄, 확실도, 경로). 규칙·진입점으로 거르기 |

MCP 서버는 저장된 분석 결과(`data/`)를 읽기만 한다. 분석을 돌리거나 파일을 쓰지 않는다.

> 회사 코드: 화면 질문과 MCP 모두 **코드가 AI 서비스로 전송된다**. 회사 PC 에서는 회사의 AI 사용 규정을 먼저 확인한다.
> 전송 없이 쓰려면 문맥 복사의 "코드 포함"을 끄면 구조(이름·파일:줄)만 복사된다.
