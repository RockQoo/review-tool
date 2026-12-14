using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.AspNetCore.Builder;
using ReviewTool.Web;

namespace ReviewTool.Desktop;

// 데스크톱 창 실행. 설치 없이 exe 하나로 쓰는 용도(회사 PC 등). 브라우저 대신 WebView2 창 안에 같은 화면을 띄운다.
internal static class Program
{
    // 창을 닫은 뒤 화면 서버가 멈추기를 기다리는 시간
    private const Int32 StopTimeoutSeconds = 5;

    [STAThread]
    private static Int32 Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (StartServer(args) is not { } app)
        {
            return 1;
        }
        if (Array.IndexOf(args, "--self-test") >= 0)
        {
            try
            {
                return SelfTestAsync(ReviewToolServer.Address(app)).GetAwaiter().GetResult();
            }
            finally
            {
                app.StopAsync().GetAwaiter().GetResult();
            }
        }
        try
        {
            Application.Run(new MainForm(ReviewToolServer.Address(app)));
        }
        finally
        {
            Task.Run(() => app.StopAsync()).Wait(TimeSpan.FromSeconds(StopTimeoutSeconds));
        }
        return 0;
    }

    // 화면 서버를 띄운다. 실패하면 알리고(자체 확인이면 표준 출력, 아니면 메시지 창) null
    private static WebApplication? StartServer(string[] args)
    {
        try
        {
            // 대상 설정·분석 결과(targets/, data/)는 exe 옆(개발 중이면 저장소 루트)에 둔다.
            // 화면 파일은 exe 안의 zip 을 사용자 폴더에 풀어 쓴다(개발 중이면 빌드 출력).
            var web = WebAssets.Prepare();
            var app =
                ReviewToolServer.Build(args, port: 0, root: DataRoot(), contentRoot: web.ContentRoot,
                                       staticAssetsManifest: web.Manifest);
            app.StartAsync().GetAwaiter().GetResult();
            return app;
        }
        catch (Exception ex)
        {
            if (Array.IndexOf(args, "--self-test") >= 0)
            {
                Console.WriteLine("FAIL 서버 시작: " + ex);
                return null;
            }
            MessageBox.Show("화면 서버를 시작하지 못했습니다.\n\n" + ex.Message, "review-tool", MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
            return null;
        }
    }

    // 자체 확인 요청 하나의 시간 제한
    private const Int32 SelfTestTimeoutSeconds = 20;
    // 화면 HTML 이 참조해야 하는 css·js 파일 수의 최소
    private const Int32 MinReferencedFiles = 3;

    // 창 없이 확인: 화면과 정적 파일(단일 exe 에서 풀린 wwwroot·framework 파일)이 오는지. 결과는 표준 출력, 실패하면 1.
    private static async Task<Int32> SelfTestAsync(string address)
    {
        using var http = new System.Net.Http.HttpClient { BaseAddress = new Uri(address) };
        http.Timeout = TimeSpan.FromSeconds(SelfTestTimeoutSeconds);
        var failed = 0;
        var home = await http.GetStringAsync("");
        // 컴포넌트 CSS 묶음(데스크톱도 Web 이름 그대로 제공된다)
        const string styles = "ReviewTool.Web.styles.css";
        Console.WriteLine($"address {address}");
        foreach (var path in new[] { "app.css", styles, "_framework/blazor.web.js", "lib/cytoscape/cytoscape.min.js",
                                    "lib/lucide/shield-alert.svg", "js/graph.js" })
        {
            // 화면은 지문 붙은 이름(app.abc123.css)으로 참조할 수 있어 원래 이름으로도 확인한다
            failed += await IsReachableAsync(http, path, path) ? 0 : 1;
        }
        // 화면 HTML 이 실제로 참조하는 파일(지문 붙은 이름)도 전부 받아 본다
        var refs = System.Text.RegularExpressions.Regex.Matches(home, @"(?:href|src)=""(?<u>[^""#?]+\.(?:css|js))""")
            .Select(m => m.Groups["u"].Value).Where(u => !u.Contains("://", StringComparison.Ordinal)).Distinct()
            .ToList();
        foreach (var path in refs)
        {
            failed += await IsReachableAsync(http, path.TrimStart('/'), $"{path} (화면이 참조)") ? 0 : 1;
        }
        failed += refs.Count >= MinReferencedFiles ? 0 : 1;
        Console.WriteLine($"root {DataRoot()}");
        return failed == 0 ? 0 : 1;
    }

    // 파일 하나를 받아 결과 줄을 쓰고 성공 여부를 돌려준다
    private static async Task<bool> IsReachableAsync(System.Net.Http.HttpClient http, string requestPath,
                                                     string shownPath)
    {
        using var res = await http.GetAsync(requestPath);
        var isOk = res.IsSuccessStatusCode;
        Console.WriteLine($"{(isOk ? "ok  " : "FAIL")} {(Int32)res.StatusCode} {shownPath}");
        return isOk;
    }

    // exe 가 있는 폴더부터 위로 ReviewTool.slnx 를 찾으면(개발 중) 저장소 루트, 아니면 exe 폴더
    private static string DataRoot()
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        for (var dir = new DirectoryInfo(exeDir); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ReviewTool.slnx")))
            {
                return dir.FullName;
            }
        }
        return exeDir;
    }
}
