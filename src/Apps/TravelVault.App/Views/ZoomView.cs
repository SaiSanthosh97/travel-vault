using System.Text;
using Android.Webkit;
using TravelVault.App.ViewModels;
using NativeWebView = Android.Webkit.WebView;

namespace TravelVault.App.Views;

/// <summary>
/// Shows a ticket's pages with pinch and double-tap zoom, using Android's web view for its smooth zooming.
/// The pages are handed over from memory: nothing is written to disk or cached, scripts are off, and every other
/// address is refused, so nothing can be loaded from the internet.
/// </summary>
public sealed class ZoomView : Microsoft.Maui.Controls.WebView
{
    private const string Home = "https://ticket.invalid/";
    private IReadOnlyList<PageImage> _pages = [];

    public ZoomView() => HandlerChanged += (_, _) => Load();

    public void Show(IReadOnlyList<PageImage> pages)
    {
        _pages = pages;
        Load();
    }

    private void Load()
    {
        if (_pages.Count == 0 || Handler?.PlatformView is not NativeWebView web)
        {
            return;
        }

        var s = web.Settings;
        s.JavaScriptEnabled = false;
        s.AllowFileAccess = false;
        s.AllowContentAccess = false;
        s.CacheMode = CacheModes.NoCache;
        s.SetSupportZoom(true);
        s.BuiltInZoomControls = true;
        s.DisplayZoomControls = false;
        s.UseWideViewPort = true;
        s.LoadWithOverviewMode = true;
        web.SetWebViewClient(new MemoryPages(_pages));
        web.LoadUrl(Home);
    }

    private sealed class MemoryPages(IReadOnlyList<PageImage> pages) : WebViewClient
    {
        private static readonly Dictionary<string, string> NoStore = new() { ["Cache-Control"] = "no-store" };

        public override bool ShouldOverrideUrlLoading(NativeWebView? view, IWebResourceRequest? request) => true;

        public override WebResourceResponse? ShouldInterceptRequest(NativeWebView? view, IWebResourceRequest? request)
        {
            var url = request?.Url?.ToString() ?? "";
            if (url == Home)
            {
                // A fixed page width (not "device-width") keeps double-tap zoom on.
                var html = new StringBuilder("<!DOCTYPE html><html><head><meta name='viewport' content='width=1000, minimum-scale=0.1, maximum-scale=8, user-scalable=yes'>")
                    .Append("<style>body{margin:0;background:#fff}img{display:block;width:100%;margin-bottom:16px}</style></head><body>");
                for (var i = 0; i < pages.Count; i++)
                {
                    html.Append("<img src='").Append(i).Append("'>");
                }

                return Answer("text/html", Encoding.UTF8.GetBytes(html.Append("</body></html>").ToString()));
            }

            return url.StartsWith(Home, StringComparison.Ordinal) && int.TryParse(url[Home.Length..], out var page) && page >= 0 && page < pages.Count
                ? Answer(pages[page].MediaType, pages[page].Content)
                : new WebResourceResponse("text/plain", "utf-8", 404, "Not found", NoStore, new MemoryStream());
        }

        private static WebResourceResponse Answer(string type, byte[] content) => new(type, type == "text/html" ? "utf-8" : null, 200, "OK", NoStore, new MemoryStream(content));
    }
}
