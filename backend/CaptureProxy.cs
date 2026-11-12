using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.WebUtilities;
using Yarp.ReverseProxy.Forwarder;

namespace Workflow;

public sealed class CaptureProxyOptions
{
    public string BindAddress { get; set; } = "127.0.0.1";
    public string? PublicHost { get; set; }
    public string? CertificatePath { get; set; }
    public string? CertificatePassword { get; set; }
    public string[] AllowedOrigins { get; set; } = [];
    public int IdleMinutes { get; set; } = 10;
    public int MaxPerSession { get; set; } = 4;
    public int MaxTotal { get; set; } = 64;
}
public sealed record CaptureLeaseView(string Id, string Origin, string ViewerUrl, string SourceUrl);

// Owns real Kestrel listeners, not a port-number allocator. Port zero is bound atomically by the OS.
public sealed class CaptureProxyManager(IConfiguration configuration, ILogger<CaptureProxyManager> logger) : BackgroundService
{
    static CaptureProxyManager() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    private readonly CaptureProxyOptions options = configuration.GetSection("CaptureProxy").Get<CaptureProxyOptions>() ?? new();
    private readonly ConcurrentDictionary<string, CaptureLease> leases = new();
    private readonly SemaphoreSlim gate = new(1);
    public async Task<CaptureLeaseView> Open(string session, string user, string source, Uri parent, CancellationToken ct)
    {
        var target = ProxyAddress.Parse(source);
        await ProxyAddress.Resolve(target, options, ct);
        await gate.WaitAsync(ct);
        try
        {
            Engine.Require(leases.Count < options.MaxTotal && leases.Values.Count(l => l.Session == session) < options.MaxPerSession, "撮影用ポートの上限です。使用中の画面を閉じてください。", 429);
            Engine.Require(!leases.Values.Any(l => target.Host == l.PublicUri.Host && target.Port == l.PublicUri.Port), "撮影プロキシ自身は参照できません。");
            var lease = await CaptureLease.Start(session, user, target, parent, options, logger, ct);
            leases[lease.Id] = lease;
            return lease.View;
        }
        finally { gate.Release(); }
    }
    public async Task Close(string id, string session)
    {
        if (!leases.TryGetValue(id, out var lease)) return;
        Engine.Require(lease.Session == session, "この撮影セッションの権限がありません。", 403);
        if (leases.TryRemove(id, out lease)) await lease.DisposeAsync();
    }
    public async Task CloseSession(string session)
    {
        foreach (var lease in leases.Values.Where(l => l.Session == session)) await Close(lease.Id, session);
    }
    public async Task CloseUser(string user)
    {
        foreach (var lease in leases.Values.Where(l => l.User == user)) await Close(lease.Id, lease.Session);
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try { while (await timer.WaitForNextTickAsync(stoppingToken)) foreach (var lease in leases.Values.Where(l => l.LastUsed < DateTimeOffset.UtcNow.AddMinutes(-Math.Clamp(options.IdleMinutes, 1, 60)))) await Close(lease.Id, lease.Session); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        foreach (var lease in leases.Values) await Close(lease.Id, lease.Session);
    }
    public static string Session(HttpContext c) => c.User.FindFirstValue(ClaimTypes.Sid) ?? throw new DomainError("再ログインして撮影を開始してください。", 401);
}

public static class ProxyAddress
{
    public static Uri Parse(string value)
    {
        Engine.Require(Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && value.Length <= 4096, "認証情報を含まないHTTP(S) URLを指定してください。");
        return uri!;
    }
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8);
        return b[0] is not (0 or 10 or 127) && b[0] < 224 && !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31) && !(b[0] == 192 && b[1] == 168) && !(b[0] == 100 && b[1] is >= 64 and <= 127) && !(b[0] == 198 && b[1] is 18 or 19);
    }
    public static async Task<IPAddress[]> Resolve(Uri uri, CaptureProxyOptions options, CancellationToken ct)
    {
        var trusted = options.AllowedOrigins.Any(s => string.Equals(s.TrimEnd('/'), uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase));
        Engine.Require(trusted || uri.Port is 80 or 443, "標準外ポート・社内サイトはCaptureProxy:AllowedOriginsに登録してください。");
        IPAddress[] addresses;
        try { addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct); }
        catch (SocketException) { throw new DomainError("参照先の名前解決に失敗しました。", 502); }
        Engine.Require(addresses.Length > 0 && (trusted || addresses.All(IsPublic)), "社内・ローカルアドレスはCaptureProxy:AllowedOriginsへの登録が必要です。", 403);
        return addresses;
    }
}

public sealed class CaptureLease : IAsyncDisposable
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public required string Session { get; init; }
    public required string User { get; init; }
    public required Uri Target { get; init; }
    public required Uri Parent { get; init; }
    public required CaptureProxyOptions Options { get; init; }
    public Uri PublicUri { get; private set; } = null!;
    public DateTimeOffset LastUsed { get; private set; } = DateTimeOffset.UtcNow;
    private readonly string grant = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    private readonly string cookieSecret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    private int grantUsed;
    private WebApplication app = null!;
    private HttpMessageInvoker client = null!;
    public CaptureLeaseView View => new(Id, PublicUri.GetLeftPart(UriPartial.Authority), new Uri(PublicUri, "/__orbit/view?grant=" + grant).AbsoluteUri, Target.AbsoluteUri);
    public static async Task<CaptureLease> Start(string session, string user, Uri target, Uri parent, CaptureProxyOptions options, ILogger logger, CancellationToken ct)
    {
        var lease = new CaptureLease { Session = session, User = user, Target = target, Parent = parent, Options = options };
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear(); // Never inherit the main application's URL or endpoint settings.
        builder.Logging.ClearProviders();
        var tls = !string.IsNullOrWhiteSpace(options.CertificatePath);
        Engine.Require(parent.Scheme != "https" || tls, "HTTPSポータルでは撮影用TLS証明書の設定が必要です。");
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(options.BindAddress), 0, listen => { if (tls) listen.UseHttps(options.CertificatePath!, options.CertificatePassword); }));
        builder.Services.AddHttpForwarder();
        lease.app = builder.Build();
        var handler = new SocketsHttpHandler {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = async (context, token) => {
                var uri = context.InitialRequestMessage.RequestUri!;
                var addresses = await ProxyAddress.Resolve(uri, options, token);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try { await socket.ConnectAsync(addresses, uri.Port, token); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
            }
        };
        lease.client = new HttpMessageInvoker(handler);
        lease.app.Run(lease.Handle);
        try {
            await lease.app.StartAsync(ct);
            var address = lease.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            lease.PublicUri = new UriBuilder(address) { Host = options.PublicHost ?? parent.Host }.Uri;
            logger.LogInformation("Capture listener {Id} opened for {User} on port {Port}", lease.Id, user, lease.PublicUri.Port);
            return lease;
        }
        catch { await lease.DisposeAsync(); throw; }
    }
    private async Task Handle(HttpContext c)
    {
        try
        {
            if (!string.Equals(c.Request.Host.Value, PublicUri.Authority, StringComparison.OrdinalIgnoreCase)) { c.Response.StatusCode = 400; return; }
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers["Referrer-Policy"] = "no-referrer";
            c.Response.Headers["X-Content-Type-Options"] = "nosniff";
            c.Response.Headers.ContentSecurityPolicy = $"default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; frame-src 'self'; frame-ancestors {Parent.GetLeftPart(UriPartial.Authority)} 'self'; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
            var path = c.Request.Path.Value ?? "/";
            if (path == "/__orbit/view" && c.Request.Query["grant"] == grant && Interlocked.CompareExchange(ref grantUsed, 1, 0) == 0)
                c.Response.Cookies.Append("Orbit.Capture." + Id, cookieSecret, new CookieOptions { HttpOnly = true, Secure = PublicUri.Scheme == "https", SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromMinutes(60) });
            else if (c.Request.Cookies["Orbit.Capture." + Id] != cookieSecret) { c.Response.StatusCode = 401; return; }
            LastUsed = DateTimeOffset.UtcNow;
            if (path == "/__orbit/view") { c.Response.ContentType = "text/html; charset=utf-8"; await c.Response.WriteAsync(ShellHtml()); return; }
            if (path == "/__orbit/shell.js") { c.Response.ContentType = "text/javascript"; await c.Response.WriteAsync(ShellScript()); return; }
            if (path == "/__orbit/go") {
                var url = ProxyAddress.Parse(c.Request.Query["url"].ToString());
                c.Response.ContentType = "text/html";
                await c.Response.WriteAsync("<!doctype html><html><body>別サイトへ移動しています。</body></html>"); return;
            }
            if (!HttpMethods.IsGet(c.Request.Method) && !HttpMethods.IsHead(c.Request.Method)) { c.Response.StatusCode = 405; return; }
            Uri target;
            if (path == "/__orbit/resource") target = ProxyAddress.Parse(c.Request.Query["url"].ToString());
            else {
                if (path.StartsWith("/__orbit/", StringComparison.Ordinal)) { c.Response.StatusCode = 404; return; }
                target = new Uri(Target.GetLeftPart(UriPartial.Authority) + path + c.Request.QueryString);
            }
            await ProxyAddress.Resolve(target, Options, c.RequestAborted);
            c.Response.Headers.ContentSecurityPolicy += "; sandbox allow-same-origin";
            var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
            await forwarder.SendAsync(c, target.GetLeftPart(UriPartial.Authority) + "/", client, new ForwarderRequestConfig { ActivityTimeout = TimeSpan.FromSeconds(30) }, new CaptureTransformer(this, target));
        }
        catch (DomainError e) { if (!c.Response.HasStarted) { c.Response.StatusCode = e.Status; await c.Response.WriteAsync(e.Message); } }
        catch (Exception) { if (!c.Response.HasStarted) { c.Response.StatusCode = 502; await c.Response.WriteAsync("参照先を取得できませんでした。"); } }
    }
    public string RewriteUrl(string value, Uri basis, bool navigation)
    {
        if (value.StartsWith('#') || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return value;
        if (!Uri.TryCreate(basis, value, out var uri) || uri.Scheme is not ("http" or "https")) return "about:blank";
        if (uri.GetLeftPart(UriPartial.Authority) == Target.GetLeftPart(UriPartial.Authority)) return uri.PathAndQuery + uri.Fragment;
        return (navigation ? "/__orbit/go?url=" : "/__orbit/resource?url=") + Uri.EscapeDataString(uri.AbsoluteUri);
    }
    public string RewriteCss(string css, Uri basis)
    {
        var rewritten = Regex.Replace(css, "url\\(\\s*(['\"]?)(.*?)\\1\\s*\\)", m => "url(\"" + RewriteUrl(m.Groups[2].Value, basis, false).Replace("\"", "%22") + "\")", RegexOptions.IgnoreCase);
        return Regex.Replace(rewritten, "@import\\s+(['\"])(.*?)\\1", m => "@import \"" + RewriteUrl(m.Groups[2].Value, basis, false).Replace("\"", "%22") + "\"", RegexOptions.IgnoreCase);
    }
    public string RewriteHtml(string html, Uri basis)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var baseHref = doc.QuerySelector("base[href]")?.GetAttribute("href");
        if (Uri.TryCreate(basis, baseHref, out var declaredBase)) basis = declaredBase;
        foreach (var el in doc.QuerySelectorAll("script,base,meta[http-equiv],object,embed,iframe")) el.Remove();
        foreach (var el in doc.All)
        {
            foreach (var attr in el.Attributes.ToArray()) {
                if (attr.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase) || attr.Name is "integrity" or "nonce" or "srcdoc" or "srcset" or "ping") el.RemoveAttribute(attr.Name);
                else if (attr.Name is "href" or "src" or "action" or "poster" or "background" or "xlink:href") el.SetAttribute(attr.Name, RewriteUrl(attr.Value, basis, el.LocalName is "a" or "area" or "form"));
                else if (attr.Name == "style") el.SetAttribute("style", RewriteCss(attr.Value, basis));
            }
            if (el.LocalName is "a" or "area" or "form") el.SetAttribute("target", "_self");
            if (el.LocalName == "style") el.TextContent = RewriteCss(el.TextContent, basis);
        }
        return "<!doctype html>" + doc.DocumentElement.OuterHtml;
    }
    private string ShellHtml() => "<!doctype html><html lang='ja'><meta charset='utf-8'><title>ORBIT Web capture</title><style>body{margin:0;font:14px sans-serif;color:#285c49}header{height:45px;display:flex;align-items:center;gap:16px;padding:0 12px;background:#edf4ed}button{padding:6px 15px}#status{flex:1;font-size:12px}canvas{width:100%;height:auto}iframe{border:0}</style><header><span id='status'>読み込み中…</span><button id='capture'>決定・画像を添付</button></header><canvas id='canvas' content='drawable' width='1000' height='560'><div id='drawable' drawable style='width:1000px;height:560px;background:white'><iframe id='site' title='参照サイト' width='1000' height='560' sandbox='allow-same-origin'></iframe></div></canvas><script src='/__orbit/shell.js'></script></html>";
    private string ShellScript() => "const config=" + Json.Write(new { parentOrigin = Parent.GetLeftPart(UriPartial.Authority), targetOrigin = Target.GetLeftPart(UriPartial.Authority), start = Target.PathAndQuery + Target.Fragment, id = Id }) + ";\n" + """
        history.replaceState(null,'','/__orbit/view');
        const canvas=document.getElementById('canvas'),site=document.getElementById('site'),drawable=document.getElementById('drawable'),button=document.getElementById('capture'),status=document.getElementById('status');
        let paintError='未描画';
        function report(type,data={}){parent.postMessage({type,id:config.id,...data},config.parentOrigin);}
        const supported='content' in HTMLCanvasElement.prototype && 'drawElementImage' in CanvasRenderingContext2D.prototype;
        if(!supported){button.disabled=true;status.textContent='Chrome 157以降のHTML-in-Canvas対応ブラウザーが必要です。';report('orbit:error',{message:status.textContent});}
        const ctx=canvas.getContext('2d');
        canvas.addEventListener('paint',()=>{try{ctx.clearRect(0,0,1000,560);ctx.drawElementImage(drawable,0,0,1000,560);paintError='';}catch(e){paintError=e.message;}});
        site.addEventListener('load',()=>{try{const current=new URL(site.contentWindow.location.href);if(current.pathname==='/__orbit/go'){button.disabled=true;report('orbit:navigate',{url:current.searchParams.get('url')});return;}}catch(e){report('orbit:error',{message:'参照ページにアクセスできません。'});button.disabled=true;return;}button.disabled=!supported;status.textContent='ページ内を移動し、目的の画面で決定してください。';if(supported)canvas.requestPaint();});
        site.src=config.start;
        window.addEventListener('message',e=>{if(e.origin===location.origin && e.source===site.contentWindow && e.data?.type==='orbit:navigate')report('orbit:navigate',{url:e.data.url});});
        button.addEventListener('click',async()=>{button.disabled=true;try{
          const doc=site.contentDocument,href=site.contentWindow.location.href;
          if(!doc||!href.startsWith(location.origin+'/')||new URL(href).pathname.startsWith('/__orbit/'))throw Error('この画面は撮影できません。');
          await doc.fonts.ready;
          await Promise.all(Array.from(doc.images).map(img=>img.complete?Promise.resolve():new Promise(r=>{img.addEventListener('load',r,{once:true});img.addEventListener('error',r,{once:true});setTimeout(r,4000);})));
          await new Promise((resolve,reject)=>{const done=()=>{clearTimeout(timer);paintError?reject(Error(paintError)):resolve();};const timer=setTimeout(()=>{canvas.removeEventListener('paint',done);reject(Error('描画タイムアウト'));},5000);canvas.addEventListener('paint',done,{once:true});canvas.requestPaint();});
          const blob=await new Promise((resolve,reject)=>canvas.toBlob(b=>b?resolve(b):reject(Error('画像化失敗')),'image/png'));
          if(blob.size>10*1024*1024)throw Error('画像サイズが10MBを超えています。');
          const sourceUrl=config.targetOrigin+new URL(href).pathname+new URL(href).search+new URL(href).hash;
          report('orbit:captured',{blob,sourceUrl,name:doc.title||'Webスナップショット',capturedAt:new Date().toISOString()});
        }catch(e){status.textContent=e.message;report('orbit:error',{message:e.message});}finally{button.disabled=false;}});
        """;
    public async ValueTask DisposeAsync()
    {
        if (app != null) { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await app.StopAsync(timeout.Token); await app.DisposeAsync(); }
        client?.Dispose();
    }
}

internal sealed class CaptureTransformer(CaptureLease lease, Uri target) : HttpTransformer
{
    public override ValueTask TransformRequestAsync(HttpContext c, HttpRequestMessage request, string prefix, CancellationToken ct)
    {
        // Copy no browser credentials, forwarded headers, Origin or Referer into the upstream site.
        request.RequestUri = target; request.Headers.Clear();
        request.Headers.TryAddWithoutValidation("User-Agent", "ORBIT-Capture/1.0");
        request.Headers.TryAddWithoutValidation("Accept", c.Request.Headers.Accept.ToString());
        request.Headers.TryAddWithoutValidation("Accept-Language", c.Request.Headers.AcceptLanguage.ToString());
        return ValueTask.CompletedTask;
    }
    public override async ValueTask<bool> TransformResponseAsync(HttpContext c, HttpResponseMessage? response, CancellationToken ct)
    {
        if (response == null) return false;
        c.Response.StatusCode = (int)response.StatusCode;
        if (response.Headers.Location is { } location) { c.Response.Headers.Location = lease.RewriteUrl(location.ToString(), target, c.Request.Path != "/__orbit/resource"); return false; }
        var type = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        c.Response.ContentType = type;
        if (type is "text/html" or "text/css") {
            const int limit = 8 * 1024 * 1024;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream(); var bytes = new byte[16384]; int count;
            while ((count = await source.ReadAsync(bytes, ct)) > 0) { if (buffer.Length + count > limit) throw new DomainError("参照ページが8MBを超えています。", 413); buffer.Write(bytes, 0, count); }
            Encoding encoding;
            try { encoding = Encoding.GetEncoding(response.Content.Headers.ContentType?.CharSet?.Trim('"') ?? "utf-8"); } catch (ArgumentException) { encoding = Encoding.UTF8; }
            var text = encoding.GetString(buffer.ToArray());
            var output = type == "text/html" ? lease.RewriteHtml(text, target) : lease.RewriteCss(text, target);
            c.Response.ContentType = type + "; charset=utf-8";
            await c.Response.WriteAsync(output, ct); return false;
        }
        return true; // Binary assets stream through YARP, still on the same capture port.
    }
}
