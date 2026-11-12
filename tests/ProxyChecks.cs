using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow;

public static class ProxyChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders(); builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var upstream = builder.Build();
        string origin = "";
        upstream.MapGet("/docs/page", () => Results.Content($"<html><head><title>Fixture</title><base href='/docs/'><link rel='stylesheet' href='/style.css'></head><body><a href='{origin}/docs/next?q=one'>next</a><img src='https://cdn.example.com/image.png'><a href='https://example.org/other'>other site</a><script>alert(1)</script><div onclick='alert(1)'>content</div></body></html>", "text/html"));
        upstream.MapGet("/docs/next", () => Results.Content("<h1>Next page</h1>", "text/html"));
        upstream.MapGet("/style.css", () => Results.Content("body{background:url('https://cdn.example.com/bg.png')}", "text/css"));
        upstream.MapGet("/redirect", () => Results.Redirect("/docs/next"));
        upstream.MapGet("/outside", () => Results.Redirect("https://example.org/other"));
        upstream.MapGet("/headers", (HttpContext c) => Results.Text(c.Request.Headers.Cookie + "|" + c.Request.Headers.Authorization + "|" + c.Request.Headers.Origin));
        upstream.MapGet("/cookies", (HttpContext c) => { c.Response.Cookies.Append("UpstreamSecret", "do-not-leak"); return Results.Text("cookie"); });
        await upstream.StartAsync();
        origin = upstream.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["CaptureProxy:AllowedOrigins:0"] = origin, ["CaptureProxy:MaxPerSession"] = "2", ["CaptureProxy:MaxTotal"] = "5" }).Build();
        using var manager = new CaptureProxyManager(configuration, NullLogger<CaptureProxyManager>.Instance);
        await manager.StartAsync(default);
        try
        {
            var parent = new Uri("http://127.0.0.1:5080");
            var a = await manager.Open("session-a", "admin", origin + "/docs/page", parent, default);
            var b = await manager.Open("session-b", "admin", origin + "/docs/page", parent, default);
            check(new Uri(a.Origin).Port != new Uri(b.Origin).Port, "same user in different login sessions receives separate live ports");
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, CookieContainer = new CookieContainer() };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            check((await client.GetAsync(a.Origin + "/docs/page")).StatusCode == HttpStatusCode.Unauthorized, "capture port requires its lease grant");
            var shell = await client.GetStringAsync(a.ViewerUrl);
            check(shell.Contains("content='drawable'") && shell.Contains("id='site'"), "canvas and iframe shell served from allocated port");
            using (var untrusted = new HttpClient(new HttpClientHandler { UseProxy = false })) check((await untrusted.GetAsync(a.ViewerUrl)).StatusCode == HttpStatusCode.Unauthorized, "launch grant can only be redeemed once");
            var html = await client.GetStringAsync(a.Origin + "/docs/page");
            check(html.Contains("/docs/next?q=one") && !html.Contains(origin), "site remains at origin root with original paths");
            check(!html.Contains("<script") && !html.Contains("onclick") && !html.Contains("<base"), "untrusted active markup removed");
            check(html.Contains("/__orbit/resource?url=") && html.Contains("/__orbit/go?url="), "external resources relayed locally and external navigation routed to new lease");
            var css = await client.GetStringAsync(a.Origin + "/style.css");
            check(css.Contains("/__orbit/resource?url="), "CSS image origins rewritten onto same capture port");
            var redirect = await client.GetAsync(a.Origin + "/redirect");
            check(redirect.Headers.Location?.ToString() == "/docs/next", "same-site redirect retains root path");
            var outside = await client.GetAsync(a.Origin + "/outside");
            check(outside.Headers.Location?.ToString().StartsWith("/__orbit/go?url=") == true, "external redirect cannot escape capture navigation");
            handler.CookieContainer.Add(new Uri(a.Origin), new Cookie("Orbit.Session", "workflow-auth-secret"));
            using var request = new HttpRequestMessage(HttpMethod.Get, a.Origin + "/headers"); request.Headers.TryAddWithoutValidation("Authorization", "Bearer secret"); request.Headers.TryAddWithoutValidation("Origin", parent.ToString());
            var headers = await (await client.SendAsync(request)).Content.ReadAsStringAsync();
            check(headers == "||", "application cookies and authorization never reach upstream");
            var cookies = await client.GetAsync(a.Origin + "/cookies"); check(!cookies.Headers.Contains("Set-Cookie"), "upstream cookies never reach browser cookie jar");
            check((await client.GetAsync(a.Origin + "/__orbit/resource?url=" + Uri.EscapeDataString("http://169.254.169.254/latest/meta-data"))).StatusCode == HttpStatusCode.Forbidden, "resource relay blocks unapproved private destination");
            try { await manager.Close(a.Id, "session-b"); check(false, "cross-session close blocked"); } catch (DomainError e) { check(e.Status == 403, "cross-session close blocked"); }
            var extra = await manager.Open("session-a", "admin", origin + "/docs/page", parent, default);
            try { await manager.Open("session-a", "admin", origin + "/docs/page", parent, default); check(false, "session listener limit enforced"); } catch (DomainError e) { check(e.Status == 429, "session listener limit enforced"); }
            await manager.CloseSession("session-a");
            try { await client.GetAsync(a.Origin); check(false, "logout releases actual listening socket"); } catch (HttpRequestException) { check(true, "logout releases actual listening socket"); }
            using var bClient = new HttpClient(new HttpClientHandler { UseProxy = false });
            check((await bClient.GetAsync(b.ViewerUrl)).IsSuccessStatusCode, "closing one session preserves other session listener");
            await manager.CloseSession("session-b");
            check(!ProxyAddress.IsPublic(IPAddress.Parse("127.0.0.1")) && !ProxyAddress.IsPublic(IPAddress.Parse("::ffff:169.254.169.254")) && ProxyAddress.IsPublic(IPAddress.Parse("8.8.8.8")), "address validation covers mapped IPv6 and public destinations");
        }
        finally { await manager.StopAsync(default); await upstream.StopAsync(); }
    }
}
