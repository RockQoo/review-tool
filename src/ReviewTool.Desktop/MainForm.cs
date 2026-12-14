using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ReviewTool.Desktop;

// WebView2 창. 화면 서버 주소(127.0.0.1) 밖으로 나가는 링크는 창 안에서 열지 않고 기본 브라우저로 넘긴다.
internal sealed class MainForm : Form
{
    private readonly string _address;
    private readonly WebView2 _view = new() { Dock = DockStyle.Fill };

    // 처음 여는 창 크기
    private const Int32 InitialWidth = 1600;
    private const Int32 InitialHeight = 1000;

    public MainForm(string address)
    {
        _address = address;
        // 화면이 열리면 페이지 제목으로 바뀐다
        Text = "review-tool (여는 중)";
        Size = new Size(InitialWidth, InitialHeight);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(_view);
        Load += async (_, _) => await StartAsync();
    }

    private async System.Threading.Tasks.Task StartAsync()
    {
        try
        {
            // 브라우저 데이터(쿠키·localStorage)는 exe 옆이 아니라 사용자 폴더에(읽기 전용 위치에서도 실행되게)
            var userData =
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "review-tool",
                             "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await _view.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or InvalidOperationException or
                                   System.Runtime.InteropServices.COMException)
        {
            // WebView2 런타임이 없으면(Windows 10 일부) 기본 브라우저로 연다
            MessageBox.Show("WebView2 런타임을 찾지 못해 기본 브라우저로 엽니다.\n" + ex.Message, "review-tool");
            Process.Start(new ProcessStartInfo(_address) { UseShellExecute = true });
            return;
        }
        HookAndNavigate();
    }

    // 새 창·밖 주소는 기본 브라우저로 보내고, 창 제목을 화면 제목에 맞춘 뒤 화면을 연다
    private void HookAndNavigate()
    {
        _view.CoreWebView2.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenOutside(e.Uri);
        };
        _view.CoreWebView2.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith(_address, StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
                OpenOutside(e.Uri);
            }
        };
        _view.CoreWebView2.DocumentTitleChanged += (_, _) => Text = _view.CoreWebView2.DocumentTitle;
        _view.CoreWebView2.Navigate(_address);
    }

    private static void OpenOutside(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) &&
            (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
        {
            Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
        }
    }
}
