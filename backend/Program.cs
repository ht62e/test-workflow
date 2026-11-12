using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.StaticFiles;
using Workflow;

if (args.Length == 4 && args[0] == "--restore-backup" && args[2] == "--target") {
    try { await BackupRecovery.Restore(args[1], args[3]); } catch (Exception e) { Console.Error.WriteLine("復元に失敗しました: " + e.Message); Environment.ExitCode = 1; } return;
}
var builder = WebApplication.CreateBuilder(args);
var dataDir = Path.GetFullPath(builder.Configuration["DataDirectory"] ?? Path.Combine(builder.Environment.ContentRootPath, "data"));
Directory.CreateDirectory(dataDir);
builder.Services.AddDbContext<AppDb>(o => o.UseSqlite($"Data Source={Path.Combine(dataDir, "workflow.db")}"));
var protection = builder.Services.AddDataProtection().PersistKeysToFileSystem(new(Path.Combine(dataDir, "keys"))).SetApplicationName("OrbitWorkflow");
if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
builder.Services.AddScoped<DirectoryAuth>();
builder.Services.AddScoped<Operations>();
builder.Services.AddScoped<OperationsMaintenance>();
builder.Services.AddHostedService<OperationsWorker>();
builder.Services.AddSingleton<PasswordHasher<Person>>();
builder.Services.AddSingleton<CaptureProxyManager>();
builder.Services.AddHostedService(s => s.GetRequiredService<CaptureProxyManager>());
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o => {
    o.Cookie.Name = "Orbit.Session"; o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    o.ExpireTimeSpan = TimeSpan.FromHours(8); o.SlidingExpiration = true;
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    o.Events.OnValidatePrincipal = async c => {
        var id = c.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var ops = c.HttpContext.RequestServices.GetRequiredService<Operations>();
        if (id == null || !await ops.Active(id) || (await ops.Account(id)).Stamp.ToString() != (c.Principal?.FindFirstValue("stamp") ?? "0")) { c.RejectPrincipal(); await c.HttpContext.SignOutAsync(); }
    };
});
builder.Services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("Admin")));
builder.Services.AddAntiforgery(o => o.HeaderName = "X-CSRF-TOKEN");
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddRateLimiter(o => {
    o.RejectionStatusCode = 429;
    o.AddPolicy("login", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new() { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 12 * 1024 * 1024);
var app = builder.Build();
using (var scope = app.Services.CreateScope()) {
    var db = scope.ServiceProvider.GetRequiredService<AppDb>(); await db.Database.EnsureCreatedAsync();
    if (!await db.People.AnyAsync(p => p.Login == "admin")) {
        var admin = new Person { Id = "admin", Login = "admin", Name = "システム管理者", IsAdmin = true };
        admin.PasswordHash = scope.ServiceProvider.GetRequiredService<PasswordHasher<Person>>().HashPassword(admin, "admin");
        db.People.Add(admin); await db.SaveChangesAsync();
    }
    var ops = scope.ServiceProvider.GetRequiredService<Operations>();
    foreach (var t in await db.Templates.ToListAsync()) if (!(await ops.Get<List<TemplateRevision>>("template:" + t.Id, [])).Any()) await ops.SaveTemplateRevision(t, t.OwnerId, false);
    await db.SaveChangesAsync();
}
app.Use(async (c, next) => {
    c.Response.Headers["X-Content-Type-Options"] = "nosniff";
    c.Response.Headers["Referrer-Policy"] = "same-origin";
    c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; worker-src 'self'; manifest-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' blob: data:; font-src 'self'; connect-src 'self' ws: wss:; frame-src 'self' https: http:; frame-ancestors 'self'; object-src 'none'; base-uri 'self'";
    try { await next(); }
    catch (DomainError e) { c.Response.StatusCode = e.Status; await c.Response.WriteAsJsonAsync(new { error = e.Message }); }
    catch (DbUpdateConcurrencyException) { c.Response.StatusCode = 409; await c.Response.WriteAsJsonAsync(new { error = "他の操作で更新されました。再読み込みしてください。" }); }
    catch (BadHttpRequestException) { c.Response.StatusCode = 400; await c.Response.WriteAsJsonAsync(new { error = "入力形式またはファイルサイズが不正です。" }); }
    catch (Exception e) { app.Logger.LogError(e, "Request failed"); c.Response.StatusCode = 500; await c.Response.WriteAsJsonAsync(new { error = "処理に失敗しました。サーバーログを確認してください。" }); }
});
app.UseRateLimiter(); app.UseAuthentication(); app.UseAuthorization();
app.Use(async (c, next) => {
    if (c.Request.Path.StartsWithSegments("/api")) {
        c.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsPost(c.Request.Method) || HttpMethods.IsPut(c.Request.Method) || HttpMethods.IsDelete(c.Request.Method)) {
            try { await c.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(c); }
            catch (AntiforgeryValidationException) { c.Response.StatusCode = 400; await c.Response.WriteAsJsonAsync(new { error = "セッションを再読み込みしてください（CSRF）。" }); return; }
        }
    }
    await next();
});
app.UseDefaultFiles();
var contentTypes = new FileExtensionContentTypeProvider();
contentTypes.Mappings[".webmanifest"] = "application/manifest+json";
app.UseStaticFiles(new StaticFileOptions {
    ContentTypeProvider = contentTypes,
    OnPrepareResponse = context => {
        if (context.File.Name is "index.html" or "sw.js" or "manifest.webmanifest" or "offline.html") context.Context.Response.Headers.CacheControl = "no-store";
        if (context.File.Name == "sw.js") context.Context.Response.Headers["Service-Worker-Allowed"] = "/";
    }
});
app.MapGet("/api/auth/csrf", (HttpContext c, IAntiforgery a) => Results.Ok(new { token = a.GetAndStoreTokens(c).RequestToken }));
app.MapPost("/api/auth/login", async (LoginInput input, AppDb db, DirectoryAuth ldap, PasswordHasher<Person> hasher, HttpContext c) => {
    Engine.Require(input.Login.Length <= 100 && input.Password.Length <= 500, "認証情報が不正です。");
    var login = input.Login.Trim().ToLowerInvariant();
    Person? user;
    if (login == "admin") {
        user = await db.People.SingleAsync(p => p.Login == "admin");
        if (hasher.VerifyHashedPassword(user, user.PasswordHash!, input.Password) == PasswordVerificationResult.Failed) user = null;
    } else user = await ldap.Authenticate(login, input.Password);
    var ops = c.RequestServices.GetRequiredService<Operations>();
    if (user == null || !await ops.Active(user.Id)) return Results.Json(new { error = "IDまたはパスワードが正しくないか、アカウントが無効です。" }, statusCode: 401);
    if (c.User.FindFirstValue(ClaimTypes.Sid) is { } oldSession) await c.RequestServices.GetRequiredService<CaptureProxyManager>().CloseSession(oldSession);
    await c.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user.Id), new Claim(ClaimTypes.Name, user.Name), new Claim("stamp", (await ops.Account(user.Id)).Stamp.ToString()), new Claim(ClaimTypes.Sid, Guid.NewGuid().ToString("N")), new Claim(ClaimTypes.Role, user.IsAdmin ? "Admin" : "User") }, CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.Ok(user);
}).RequireRateLimiting("login");
var api = app.MapGroup("/api").RequireAuthorization();
api.MapOperations();
api.MapGet("/auth/me", async (HttpContext c, AppDb db) => await db.People.FindAsync(Uid(c)));
api.MapPost("/auth/logout", async (HttpContext c, CaptureProxyManager captures) => { if (c.User.FindFirstValue(ClaimTypes.Sid) is { } sid) await captures.CloseSession(sid); await c.SignOutAsync(); return Results.NoContent(); });
api.MapPost("/captures", async (CaptureInput input, HttpContext c, CaptureProxyManager captures) => {
    var parent = Uri.TryCreate(c.Request.Headers.Origin.ToString(), UriKind.Absolute, out var origin) ? origin : new Uri($"{c.Request.Scheme}://{c.Request.Host}");
    return await captures.Open(CaptureProxyManager.Session(c), Uid(c), input.Url, parent, c.RequestAborted);
});
api.MapDelete("/captures/{id}", async (string id, HttpContext c, CaptureProxyManager captures) => { await captures.Close(id, CaptureProxyManager.Session(c)); return Results.NoContent(); });
api.MapGet("/directory", async (AppDb db, Operations ops) => { var people = new List<object>(); foreach (var p in await db.People.ToListAsync()) people.Add(new { p.Id, p.Login, p.Name, p.IsAdmin, Disabled = (await ops.Account(p.Id)).Disabled }); return new { people, groups = await db.Teams.ToListAsync() }; });
api.MapGet("/flows", async (AppDb db, Operations ops, HttpContext c) => {
    var result = new List<object>(); var trash = c.Request.Query["trash"] == "true";
    foreach (var f in (await db.Flows.ToListAsync()).OrderByDescending(f => f.UpdatedAt)) if ((f.Data().DeletedAt != null) == trash && await ops.CanRead(f, c) && (!trash || f.OwnerId == Uid(c))) result.Add(View(f)); return result;
});
api.MapGet("/flows/{id}", async (string id, AppDb db, HttpContext c) => View(await ReadFlow(id, db, c)));
api.MapPost("/flows", async (DraftInput input, AppDb db, Operations ops, HttpContext c) => {
    if (input.ClientDraftId != null) {
        Engine.Require(Guid.TryParseExact(input.ClientDraftId, "N", out _), "下書きIDが不正です。");
        if (await db.Flows.FindAsync(input.ClientDraftId) is { } existing) { Engine.Require(existing.OwnerId == Uid(c), "この下書きIDは使用できません。", 403); return Results.Ok(View(existing)); }
    }
    await ValidateContent(input, db, Uid(c), []);
    await ops.ValidateGroups(input.GroupIds ?? [], c);
    var f = new Flow { Id = input.ClientDraftId ?? Guid.NewGuid().ToString("N"), OwnerId = Uid(c), Payload = Json.Write(new FlowData { Title = input.Title, Contents = input.Contents, Route = input.Route, GroupIds = input.GroupIds ?? [], DueAt = input.DueAt, ForbidSelfApproval = input.ForbidSelfApproval, TemplateId = input.TemplateId, TemplateVersion = input.TemplateVersion }) };
    db.Flows.Add(f); await db.SaveChangesAsync(); return Results.Ok(View(f));
});
api.MapPut("/flows/{id}", async (string id, DraftInput input, AppDb db, Operations ops, HttpContext c) => {
    var f = await ReadFlow(id, db, c); var d = f.Data(); CheckVersion(f, input.Version);
    Engine.Require(f.OwnerId == Uid(c), "申請者のみ編集できます。", 403);
    Engine.Require(d.Status is "Draft" or "Returned" or "Recalled", "処理中・完了の申請は編集できません。", 409);
    await ValidateContent(input, db, Uid(c), d.Contents.Select(x => x.FileId).OfType<string>().ToList());
    await ops.ValidateGroups(input.GroupIds ?? [], c);
    d.Title = input.Title; d.Contents = input.Contents; d.Route = input.Route;
    d.GroupIds = input.GroupIds ?? []; d.DueAt = input.DueAt; d.ForbidSelfApproval = input.ForbidSelfApproval; d.TemplateId = input.TemplateId; d.TemplateVersion = input.TemplateVersion;
    d.History.Add(new(Uid(c), "Edit", "申請内容を更新", d.Revision, DateTimeOffset.UtcNow));
    Touch(f, d); await db.SaveChangesAsync(); return View(f);
});
api.MapPost("/flows/{id}/actions", async (string id, ActionInput input, AppDb db, Operations ops, HttpContext c) => {
    var f = await ReadFlow(id, db, c); CheckVersion(f, input.Version); var d = f.Data();
    var previous = d.CurrentStage;
    if (input.Action == "Submit") {
        await ops.ValidateGroups(d.GroupIds, c); await ops.ApplyPolicy(d);
        var active = new List<Person>(); foreach (var p in await db.People.ToListAsync()) if (await ops.Active(p.Id)) active.Add(p);
        var teams = await db.Teams.AsNoTracking().ToListAsync(); foreach (var team in teams) team.MemberIds = team.MemberIds.Where(id => active.Any(p => p.Id == id)).ToList();
        Engine.Submit(f, d, Uid(c), active, teams);
    }
    else Engine.Act(f, d, Uid(c), input.Action, input.Comment);
    var activated = d.Status == "Pending" && (input.Action == "Submit" || d.CurrentStage != previous);
    if (activated) await ops.ApplyDelegates(f, d);
    Touch(f, d);
    if (activated) await ops.Notify(Operations.Waiting(d), f, "あなたの照査・承認・回覧の番です。");
    if (input.Action != "Submit") await ops.Notify([f.OwnerId], f, $"申請の状態が更新されました：{d.Status} / {input.Action}");
    await db.SaveChangesAsync(); return View(f);
});
api.MapGet("/templates", async (AppDb db, Operations ops, HttpContext c) => {
    var groups = await db.Teams.ToListAsync();
    var result = new List<object>(); foreach (var t in await db.Templates.ToListAsync()) if (t.OwnerId == Uid(c) || Policy.Visible(t.Audience, Uid(c), groups) || await ops.CanEditTemplate(t, c)) result.Add(await ops.TemplateView(t, c)); return result;
});
api.MapPost("/templates", async (TemplateInput input, AppDb db, Operations ops, HttpContext c) => {
    Engine.ValidateRoute(input.Route);
    Engine.Require(!string.IsNullOrWhiteSpace(input.Name) && input.Name.Length <= 100, "テンプレート名が必要です。");
    await ValidateAudience(input.Audience, db, c);
    var t = new RouteTemplate { Name = input.Name, OwnerId = Uid(c), Audience = input.Audience, Route = input.Route };
    db.Templates.Add(t); await ops.SaveTemplateRevision(t, Uid(c), input.ForbidSelfApproval); await db.SaveChangesAsync(); return await ops.TemplateView(t, c);
});
api.MapDelete("/templates/{id}", async (string id, AppDb db, Operations ops, HttpContext c) => {
    var t = await db.Templates.FindAsync(id) ?? throw new DomainError("テンプレートが見つかりません。", 404);
    Engine.Require(await ops.CanEditTemplate(t, c), "削除権限がありません。", 403);
    db.Templates.Remove(t); await db.SaveChangesAsync(); return Results.NoContent();
});
api.MapPost("/files", async (HttpContext c, AppDb db, Operations ops) => {
    var form = await c.Request.ReadFormAsync(); var file = form.Files.FirstOrDefault();
    Engine.Require(file != null && file.Length is > 0 and <= 10 * 1024 * 1024, "添付は10MB以下のPDFまたはPNGにしてください。");
    using var stream = new MemoryStream(); await file!.CopyToAsync(stream); var bytes = stream.ToArray();
    var pdf = bytes.AsSpan().StartsWith("%PDF-"u8); var png = bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
    Engine.Require(pdf || png, "PDFまたはPNGのみ対応しています。");
    var f = new StoredFile { OwnerId = Uid(c), Name = Path.GetFileName(file.FileName), Bytes = bytes, ContentType = pdf ? "application/pdf" : "image/png", Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
    db.Files.Add(f); await ops.Set("file:" + f.Id, new FileState(DateTimeOffset.UtcNow)); await db.SaveChangesAsync(); return new { f.Id, f.Name, f.ContentType, f.Sha256 };
});
api.MapGet("/files/{id}", async (string id, AppDb db, Operations ops, HttpContext c) => {
    var f = await db.Files.FindAsync(id) ?? throw new DomainError("ファイルが見つかりません。", 404);
    var state = await ops.Get<FileState?>("file:" + id, null); Engine.Require(state?.DeletedAt == null, "このファイルはごみ箱にあります。", 410);
    var allowed = f.OwnerId == Uid(c);
    foreach (var w in await db.Flows.ToListAsync()) if (w.Data().DeletedAt == null && Operations.FileIds(w.Data()).Contains(id) && await ops.CanRead(w, c)) allowed = true;
    Engine.Require(allowed, "閲覧権限がありません。", 403);
    c.Response.Headers.ContentDisposition = "inline";
    return Results.File(f.Bytes, f.ContentType, enableRangeProcessing: true);
});
var adminApi = api.MapGroup("/admin").RequireAuthorization("Admin");
adminApi.MapGet("/ldap", async (DirectoryAuth ldap) => (await ldap.Get()) with { BindPassword = "" });
adminApi.MapPut("/ldap", async (LdapSettings input, DirectoryAuth ldap) => { await ldap.Save(input); return Results.NoContent(); });
adminApi.MapPost("/people", async (PersonInput input, AppDb db) => {
    var login = input.Login.Trim().ToLowerInvariant();
    Engine.Require(login.Length is > 0 and <= 100 && input.Name.Length is > 0 and <= 100 && login != "admin", "ユーザーID・名前が不正です。");
    Engine.Require(!await db.People.AnyAsync(p => p.Login == login), "このIDは登録済みです。");
    var p = new Person { Login = login, Name = input.Name }; db.People.Add(p); await db.SaveChangesAsync(); return p;
});
adminApi.MapPut("/groups/{id}", async (string id, GroupInput input, AppDb db, Operations ops) => {
    Engine.Require(!string.IsNullOrWhiteSpace(input.Name) && input.Name.Length <= 100 && input.MemberIds.Count <= 1000, "グループ名・メンバーが不正です。");
    var ids = await db.People.Select(p => p.Id).ToListAsync(); Engine.Require(input.MemberIds.All(ids.Contains), "未登録メンバーがあります。");
    var t = await db.Teams.FindAsync(id); if (t == null) { t = new Team { Id = id }; db.Teams.Add(t); }
    t.Name = input.Name; t.MemberIds = input.MemberIds.Distinct().ToList(); var rules = await ops.Rules(id); await ops.Set("group:" + id, rules with { ManagerIds = rules.ManagerIds.Where(t.MemberIds.Contains).ToList() }); await db.SaveChangesAsync(); return t;
});
adminApi.MapPost("/password", async (PasswordInput input, AppDb db, PasswordHasher<Person> hasher, HttpContext c) => {
    var p = (await db.People.FindAsync(Uid(c)))!;
    Engine.Require(input.NewPassword.Length is >= 12 and <= 200, "新しいパスワードは12〜200文字で入力してください。");
    Engine.Require(hasher.VerifyHashedPassword(p, p.PasswordHash!, input.CurrentPassword) != PasswordVerificationResult.Failed, "現在のパスワードが違います。", 403);
    p.PasswordHash = hasher.HashPassword(p, input.NewPassword); var ops = c.RequestServices.GetRequiredService<Operations>(); var state = await ops.Account(p.Id); await ops.Set("account:" + p.Id, state with { Stamp = state.Stamp + 1 }); await db.SaveChangesAsync(); await c.RequestServices.GetRequiredService<CaptureProxyManager>().CloseUser(p.Id); await c.SignOutAsync(); return Results.NoContent();
});
app.MapGet("/capture-demo", () => Results.Content("<!doctype html><html lang='ja'><meta charset='utf-8'><style>body{font:18px sans-serif;padding:48px;background:#eef5f2;color:#174f45}a{color:inherit}</style><h1>ORBIT 社内資料</h1><p>HTML-in-Canvasの同一オリジン撮影を確認するページです。</p><a href='/capture-demo/detail'>詳細資料へ進む →</a></html>", "text/html"));
app.MapGet("/capture-demo/detail", () => Results.Content("<!doctype html><html lang='ja'><meta charset='utf-8'><style>body{font:18px sans-serif;padding:48px;background:#f5f3ed;color:#174f45}</style><h1>検討資料 / 詳細ページ</h1><p>この状態で「決定」を押すと、表示中のビューポートが画像として保存されます。</p></html>", "text/html"));
app.MapFallback((HttpContext c) => {
    if (c.Request.Path.StartsWithSegments("/api")) return Results.NotFound();
    if (c.Request.Path == "/sw.js" || c.Request.Path == "/manifest.webmanifest" || c.Request.Path == "/offline.html" || c.Request.Path.StartsWithSegments("/icons")) return Results.NotFound();
    var index = Path.Combine(app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"), "index.html");
    return File.Exists(index) ? Results.File(index, "text/html") : Results.Text("Build frontend first. See README.md.");
});
app.Run();

static string Uid(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
static object View(Flow f) => new { f.Id, f.OwnerId, f.Version, f.UpdatedAt, Data = f.Data() };
static async Task<Flow> ReadFlow(string id, AppDb db, HttpContext c) {
    return await c.RequestServices.GetRequiredService<Operations>().Read(id, c);
}
static void CheckVersion(Flow f, int version) => Engine.Require(f.Version == version, "他の操作で更新されました。再読み込みしてください。", 409);
static void Touch(Flow f, FlowData d) { f.Payload = Json.Write(d); f.Version++; f.UpdatedAt = DateTimeOffset.UtcNow; }
static async Task ValidateAudience(Audience a, AppDb db, HttpContext c) {
    Engine.Require(a.Kind is "Global" or "Groups", "公開範囲が不正です。");
    if (a.Kind == "Global") Engine.Require(c.User.IsInRole("Admin"), "全社公開は管理者のみ設定できます。", 403);
    else {
        var groups = await db.Teams.ToListAsync();
        Engine.Require(a.GroupIds.Count > 0 && a.GroupIds.All(id => groups.Any(g => g.Id == id && (g.MemberIds.Contains(Uid(c)) || c.User.IsInRole("Admin")))), "公開先グループの権限がありません。", 403);
    }
}
static async Task ValidateContent(DraftInput input, AppDb db, string userId, List<string> previous) {
    Engine.Require(input.Title.Length <= 200 && input.Contents.Count <= 30 && input.Route.Count <= 30, "入力上限を超えています。");
    Engine.Require(input.Contents.Select(x => x.Id).Distinct().Count() == input.Contents.Count, "添付IDが重複しています。");
    foreach (var item in input.Contents) {
        Engine.Require(item.Name.Length <= 200, "添付名は200文字以内です。");
        if (item.Kind == "Markdown") Engine.Require(item.Markdown == null || item.Markdown.Length <= 100000, "Markdown本文は100000文字以内です。");
        else {
            Engine.Require(item.Kind is "Pdf" or "Web", "添付形式が不正です。");
            var file = await db.Files.FindAsync(item.FileId ?? "");
            Engine.Require(file != null && (file.OwnerId == userId || previous.Contains(file.Id)), "ファイルの権限がありません。", 403);
            var state = await db.Settings.FindAsync("file:" + item.FileId); Engine.Require(state == null || Json.Read<FileState>(state.Payload).DeletedAt == null, "ごみ箱の添付は復元してください。");
            Engine.Require(file!.ContentType == (item.Kind == "Pdf" ? "application/pdf" : "image/png"), "添付形式が一致しません。");
            if (item.Kind == "Web") Engine.Require(Uri.TryCreate(item.SourceUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && item.CapturedAt != null, "撮影URL・日時が必要です。");
        }
    }
}
record LoginInput(string Login, string Password);
record CaptureInput(string Url);
record DraftInput(string Title, List<ContentItem> Contents, List<Stage> Route, int Version = 0, List<string>? GroupIds = null, DateTimeOffset? DueAt = null, bool ForbidSelfApproval = false, string? TemplateId = null, int? TemplateVersion = null, string? ClientDraftId = null);
record ActionInput(string Action, string Comment, int Version);
record TemplateInput(string Name, Audience Audience, List<Stage> Route, bool ForbidSelfApproval = false);
record PersonInput(string Login, string Name);
record GroupInput(string Name, List<string> MemberIds);
record PasswordInput(string CurrentPassword, string NewPassword);
public partial class Program { }
public sealed class ApiMarker { }
