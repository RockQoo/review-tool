# 개발

기술 스택, 구조, 실행과 데스크톱 exe 만들기다.

## 기술 스택

| 영역 | 사용 | 고른 이유 |
|---|---|---|
| 언어·런타임 | C# / .NET 10 | 분석·서버·화면을 한 언어로 |
| C++ 해석 | clangd (LLVM) — LSP 로 대화 | 컴파일러 수준의 정확도. C++ 파서를 직접 만들지 않는다 |
| C# 해석 | Roslyn (Microsoft.CodeAnalysis.CSharp) — .csproj 마다 컴파일 | 빌드·NuGet 복원 없이 .cs 만으로 호출 관계를 정확히 |
| 데스크톱 창 | WinForms + WebView2, self-contained 단일 exe | 회사 PC 에 .NET 설치 없이 exe 하나로 |
| 컴파일 옵션 | `.vcxproj` 읽기 → `compile_commands.json` 생성, vswhere 로 MSVC·Windows SDK 헤더 탐지 | Visual Studio 프로젝트를 그대로 분석 |
| 서버·화면 | ASP.NET Core Blazor Server (127.0.0.1 전용) | 브라우저 화면 + 내 PC 파일 접근. 소스를 보여 주는 서버라 밖에서 접속되지 않게 |
| 그래프 | Cytoscape.js | 노드 보기. 배치는 C# 이 계산해 넘긴다 |
| 아이콘 | Lucide | 보기 전환·버튼 아이콘 |
| 테스트 | xUnit (실제 clangd 로 작은 C++ 예제를 분석하는 종단 테스트 포함), 헤드리스 Edge 화면 점검(`tools/ui-check.mjs`) | 분석 결과와 화면 동작을 함께 확인 |

외부 라이브러리(Cytoscape.js, Lucide)는 `src/ReviewTool.Web/wwwroot/lib/` 에 라이선스와 함께 들어 있어 인터넷 없이 동작한다.

## 구조

```
브라우저 화면  ──>  ReviewTool.Web (Blazor Server, 127.0.0.1 전용)
                       │ 다시 분석 버튼
                       ▼
                    ReviewTool.Cpp ──LSP──> clangd (C++ 해석, 색인)
                       │
                       ▼
                    data/<대상>/trace.json  (분석 결과: 함수·호출·근거·코드)
```

| 프로젝트 | 역할 |
|---|---|
| `ReviewTool.Core` | 언어와 무관한 결과 형식(`TraceGraph`), 대상 설정(`TargetConfig`), 저장, 조회(여정·요약·흐름도), 메시지 찾기(`MessagePass`, 소스 텍스트) |
| `ReviewTool.Cpp` | C++ 어댑터. vcxproj → compile_commands.json, clangd 호출 계층으로 트리 생성 |
| `ReviewTool.CSharp` | C# 어댑터. .csproj 마다 Roslyn 컴파일(ProjectReference 연결), 진입점·호출 트리·클래스 선언 |
| `ReviewTool.Desktop` | 데스크톱 창. 화면 서버를 같은 프로세스에서 127.0.0.1 빈 포트로 띄우고 WebView2 로 보여 준다 |
| `ReviewTool.Web` | 화면. 진입점 목록 · 호출 트리 · 여정 · 요약 · 흐름도 · 클래스 · 코드 스택 |
| `ReviewTool.Cli` | 화면 없이 분석(`analyze`), 요약(`show`), 공유 보고서(`report`), 점검(`check`, `--strict` 면 확실도 높음 지적이 있을 때 종료 코드 3), clangd 응답 확인(`probe`), MCP 서버(`mcp`) |

## 실행

필요한 것: .NET 10 SDK, LLVM(clangd), Visual Studio C++ 도구(표준 헤더용).

```powershell
.\run.ps1             # 빌드 → http://127.0.0.1:5057 열기 → 화면에서 "다시 분석"
.\run.ps1 -Analyze    # 화면 없이 분석만
```

**데스크톱 창(설치 없이 exe 하나)**: `.\tools\publish-desktop.ps1` → `dist\review-tool.exe`.
.NET 런타임이 들어 있어 설치가 필요 없고(WebView2 는 Windows 11 기본), 화면 파일은 처음 실행할 때 `%LOCALAPPDATA%\review-tool\web\` 에 풀린다.
대상 설정·분석 결과는 exe 옆의 `targets\`, `data\` 에 생긴다. C++ 분석(다시 분석)에는 LLVM(clangd)과 Visual Studio C++ 도구가 따로 있어야 한다(결과 보기·C# 분석은 없어도 된다).
`review-tool.exe --self-test` 는 창 없이 화면 파일이 제대로 나오는지 확인한다.

**공유 보고서**: 화면 위 **보고서** → 범위·항목 고르기 → **만들기** → 복사 또는 내려받기. 명령줄은
`review-tool report targets/<이름>.json [--entry C2SLogin]... [--source] [--abs-paths] [--out 보고서.md]`.
