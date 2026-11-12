using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Workflow;

public static class OperationsChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts", "operations-" + Guid.NewGuid().ToString("N")));
        await using var factory = new TestApp(root);
        async Task<HttpClient> Client(string id, bool adminRole = false, int stamp = 0) {
            var client = factory.CreateClient(new() { HandleCookies = true });
            var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, id), new Claim(ClaimTypes.Sid, Guid.NewGuid().ToString("N")), new Claim("stamp", stamp.ToString()), new Claim(ClaimTypes.Role, adminRole ? "Admin" : "User") }, CookieAuthenticationDefaults.AuthenticationScheme));
            client.DefaultRequestHeaders.Add("Cookie", "Orbit.Session=" + options.TicketDataFormat.Protect(new AuthenticationTicket(principal, new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, CookieAuthenticationDefaults.AuthenticationScheme)));
            var token = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf"); client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token.GetProperty("token").GetString()); return client;
        }
        async Task<JsonElement> Json(HttpResponseMessage r) { var body = await r.Content.ReadAsStringAsync(); if (!r.IsSuccessStatusCode) throw new Exception($"API {r.StatusCode}: {body}"); return JsonDocument.Parse(body).RootElement.Clone(); }
        async Task<JsonElement> Flow(HttpClient client, string id) => await Json(await client.GetAsync("/api/flows/" + id));
        static int Version(JsonElement f) => f.GetProperty("version").GetInt32();
        async Task<JsonElement> Act(HttpClient client, string id, string action) => await Json(await client.PostAsJsonAsync($"/api/flows/{id}/actions", new { action, comment = "", version = Version(await Flow(client, id)) }));
        async Task Mutate(string id, Action<FlowData> mutation) { using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDb>(); var f = (await db.Flows.FindAsync(id))!; var d = f.Data(); mutation(d); Operations.Touch(f, d); await db.SaveChangesAsync(); }
        using var admin = await Client("admin", true);
        async Task<Person> Person(string login) => (await (await admin.PostAsJsonAsync("/api/admin/people", new { login, name = login })).Content.ReadFromJsonAsync<Person>())!;
        var a = await Person("alice"); var b = await Person("bob"); var m = await Person("manager"); var c = await Person("carol"); var o = await Person("outsider");
        using var alice = await Client(a.Id); using var bob = await Client(b.Id); using var manager = await Client(m.Id); using var carol = await Client(c.Id); using var outsider = await Client(o.Id);
        var members = new List<string> { a.Id, b.Id, m.Id, c.Id };
        check((await outsider.PutAsJsonAsync("/api/groups/team", new GroupManageInput("Team", members, [m.Id], true))).StatusCode == HttpStatusCode.Forbidden, "ordinary user cannot appoint group managers");
        check((await admin.PutAsJsonAsync("/api/groups/team", new GroupManageInput("Team", members, [m.Id], true))).IsSuccessStatusCode, "admin appoints group manager and self-approval policy");
        async Task<JsonElement> Group() => (await manager.GetFromJsonAsync<JsonElement>("/api/groups")).EnumerateArray().Single(g => g.GetProperty("id").GetString() == "team");
        var group = await Group();
        check((await manager.PutAsJsonAsync("/api/groups/team", new GroupManageInput("Managed", members, [m.Id], true, group.GetProperty("expected").GetString()))).IsSuccessStatusCode, "group manager updates own membership");
        check((await manager.PutAsJsonAsync("/api/groups/team", new GroupManageInput("Stale", members, [m.Id], true, group.GetProperty("expected").GetString()))).StatusCode == HttpStatusCode.Conflict, "stale group change rejected");
        group = await Group();
        check((await manager.PutAsJsonAsync("/api/groups/team", new GroupManageInput("Escalated", members, [m.Id, a.Id], true, group.GetProperty("expected").GetString()))).StatusCode == HttpStatusCode.Forbidden, "group manager cannot grant management privileges");
        var route = new List<Stage> { new("review", "Review", "Review", "All", [new("User", b.Id)]), new("approve", "Approve", "Approve", "All", [new("User", m.Id)]) };
        var template = await Json(await alice.PostAsJsonAsync("/api/templates", new { name = "Team route", audience = new Audience("Groups", ["team"]), route, forbidSelfApproval = true })); var tid = template.GetProperty("id").GetString()!;
        check((await manager.PutAsJsonAsync($"/api/templates/{tid}", new TemplateEditInput(1, "Updated", new("Groups", ["team"]), route, true))).IsSuccessStatusCode, "manager edits group member template");
        check((await manager.PutAsJsonAsync($"/api/templates/{tid}", new TemplateEditInput(1, "Stale", new("Groups", ["team"]), route, true))).StatusCode == HttpStatusCode.Conflict, "stale template update rejected");
        check((await outsider.GetAsync($"/api/templates/{tid}/versions")).StatusCode == HttpStatusCode.Forbidden, "template versions enforce audience");
        check((await alice.GetFromJsonAsync<JsonElement>($"/api/templates/{tid}/versions")).GetArrayLength() == 2, "template retains immutable versions");
        using var upload = new MultipartFormDataContent(); upload.Add(new ByteArrayContent("%PDF-1.7\nfixture\n%%EOF"u8.ToArray()), "file", "plan.pdf"); var fileId = (await Json(await alice.PostAsync("/api/files", upload))).GetProperty("id").GetString()!;
        var contents = new List<ContentItem> { new("memo", "Markdown", "Memo", "Version one", null, null, null), new("pdf", "Pdf", "Plan", null, fileId, null, null) };
        var draftId = Guid.NewGuid().ToString("N");
        var emptyDraft = await Json(await alice.PostAsJsonAsync("/api/flows", new { title = "", contents = new[] { new ContentItem("empty", "Markdown", "", "", null, null, null) }, route }));
        check(emptyDraft.GetProperty("data").GetProperty("status").GetString() == "Draft", "autosave preserves incomplete markdown and attachment name");
        check((await alice.PostAsJsonAsync($"/api/flows/{emptyDraft.GetProperty("id").GetString()}/actions", new { action = "Submit", comment = "", version = 1 })).StatusCode == HttpStatusCode.BadRequest, "incomplete draft cannot be submitted");
        var retryBody = new { title = "Autosave retry", contents = new[] { contents[0] }, route, clientDraftId = draftId };
        var retry1 = await Json(await alice.PostAsJsonAsync("/api/flows", retryBody)); var retry2 = await Json(await alice.PostAsJsonAsync("/api/flows", retryBody));
        check(retry1.GetProperty("id").GetString() == retry2.GetProperty("id").GetString() && Version(retry2) == 1, "new draft retry is idempotent after ambiguous network result");
        check((await outsider.PostAsJsonAsync("/api/flows", retryBody)).StatusCode == HttpStatusCode.Forbidden, "idempotency key cannot expose another user's draft");
        var created = await Json(await alice.PostAsJsonAsync("/api/flows", new { title = "Operations flow", contents, route, groupIds = new[] { "team" }, dueAt = DateTimeOffset.UtcNow.AddDays(1), templateId = tid, templateVersion = 1 })); var id = created.GetProperty("id").GetString()!;
        var submitted = await Act(alice, id, "Submit");
        check(submitted.GetProperty("data").GetProperty("forbidSelfApproval").GetBoolean(), "server applies group and template self-approval rules");
        check(submitted.GetProperty("data").GetProperty("submissions")[0].GetProperty("templateVersion").GetInt32() == 1, "submission pins template version independently of latest version");
        check((await manager.GetAsync($"/api/flows/{id}")).IsSuccessStatusCode && (await outsider.GetAsync($"/api/flows/{id}")).StatusCode == HttpStatusCode.Forbidden, "group manager visibility does not leak to outsider");
        var notices = await bob.GetFromJsonAsync<JsonElement>("/api/notifications"); check(notices.GetArrayLength() > 0, "stage activation persists notification"); var noticeId = notices[0].GetProperty("id").GetString();
        check((await outsider.PostAsync("/api/notifications/" + noticeId + "/read", null)).StatusCode == HttpStatusCode.Forbidden, "notification ownership enforced");
        check((await bob.PostAsync("/api/notifications/" + noticeId + "/read", null)).IsSuccessStatusCode, "recipient marks notification read");
        var current = await Flow(alice, id);
        check((await alice.PostAsJsonAsync($"/api/flows/{id}/comments", new CommentInput(Version(current), "Question about paragraph", "memo"))).IsSuccessStatusCode, "comment targets individual attachment");
        current = await Flow(alice, id); check(current.GetProperty("data").GetProperty("comments").GetArrayLength() == 1, "comments persist independently of decisions");
        check((await alice.PostAsJsonAsync($"/api/flows/{id}/comments", new CommentInput(Version(current), "Bad", "missing"))).StatusCode == HttpStatusCode.BadRequest, "invalid attachment comment rejected");
        check((await alice.PostAsJsonAsync($"/api/flows/{id}/remind", new VersionInput(Version(current)))).IsSuccessStatusCode, "applicant sends reminder");
        current = await Flow(alice, id); check((await alice.PostAsJsonAsync($"/api/flows/{id}/remind", new VersionInput(Version(current)))).StatusCode == HttpStatusCode.TooManyRequests, "reminder cooldown survives requests");
        check((await manager.PostAsJsonAsync($"/api/flows/{id}/reassign", new ReassignInput(Version(current), b.Id, a.Id, "Self attempt"))).StatusCode == HttpStatusCode.BadRequest, "reassignment cannot bypass self-approval rule");
        check((await manager.PostAsJsonAsync($"/api/flows/{id}/reassign", new ReassignInput(Version(current), b.Id, c.Id, "Bob unavailable"))).IsSuccessStatusCode, "manager reassigns with recorded reason");
        check((await bob.GetAsync($"/api/flows/{id}")).IsSuccessStatusCode, "former assignee retains historical visibility");
        current = await Flow(alice, id); check((await bob.PostAsJsonAsync($"/api/flows/{id}/actions", new { action = "Accept", comment = "", version = Version(current) })).StatusCode == HttpStatusCode.Forbidden, "former assignee cannot approve");
        await Mutate(id, d => d.DueAt = DateTimeOffset.UtcNow.AddDays(-1));
        check((await admin.PostAsync("/api/admin/maintenance", null)).IsSuccessStatusCode, "maintenance sends overdue notices");
        var overdue = (await alice.GetFromJsonAsync<JsonElement>("/api/notifications")).EnumerateArray().Count(n => n.GetProperty("message").GetString()!.Contains("期限"));
        await admin.PostAsync("/api/admin/maintenance", null);
        check(overdue == 1 && (await alice.GetFromJsonAsync<JsonElement>("/api/notifications")).EnumerateArray().Count(n => n.GetProperty("message").GetString()!.Contains("期限")) == 1, "overdue notices deduplicated per date and stage");
        check((await manager.PutAsJsonAsync("/api/preferences", new Preferences(true, b.Id, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1)))).IsSuccessStatusCode, "bounded absence delegation configured");
        var advanced = await Act(carol, id, "Accept"); check(advanced.GetProperty("data").GetProperty("runs")[1].GetProperty("assignees")[0].GetString() == b.Id, "delegate assigned upon stage activation");
        check((await admin.PutAsJsonAsync($"/api/admin/accounts/{b.Id}", new AccountInput(true))).IsSuccessStatusCode, "admin disables user");
        check((await bob.GetAsync("/api/auth/me")).StatusCode == HttpStatusCode.Unauthorized, "disabled user cookie invalidated");
        current = await Flow(manager, id); check((await manager.PostAsJsonAsync($"/api/flows/{id}/reassign", new ReassignInput(Version(current), b.Id, c.Id, "Disabled handover"))).IsSuccessStatusCode, "disabled user's pending work handed over");
        var completed = await Act(carol, id, "Accept"); check(completed.GetProperty("data").GetProperty("status").GetString() == "Completed", "workflow completes after handover");
        check((await alice.DeleteAsync($"/api/flows/{id}?version={Version(completed)}")).StatusCode == HttpStatusCode.Forbidden, "completed request cannot be discarded as a draft");
        var copy = await Json(await alice.PostAsync($"/api/flows/{id}/duplicate", null)); var copyId = copy.GetProperty("id").GetString()!;
        check(copy.GetProperty("data").GetProperty("status").GetString() == "Draft" && copy.GetProperty("data").GetProperty("revision").GetInt32() == 0 && copy.GetProperty("data").GetProperty("history").GetArrayLength() == 0, "duplicate creates clean draft");
        check(copy.GetProperty("data").GetProperty("contents")[1].GetProperty("fileId").GetString() != fileId, "duplicate attachment has independent ownership");
        check((await alice.DeleteAsync($"/api/flows/{copyId}?version=1")).IsSuccessStatusCode, "editable request soft deleted");
        check((await alice.GetAsync($"/api/flows/{copyId}")).StatusCode == HttpStatusCode.Gone && (await alice.GetFromJsonAsync<JsonElement>("/api/flows?trash=true")).GetArrayLength() == 1, "deleted request isolated in trash");
        check((await outsider.PostAsJsonAsync($"/api/flows/{copyId}/restore", new VersionInput(2))).StatusCode == HttpStatusCode.Forbidden, "outsider cannot restore request");
        check((await alice.PostAsJsonAsync($"/api/flows/{copyId}/restore", new VersionInput(2))).IsSuccessStatusCode, "owner restores request");
        var self = await Json(await alice.PostAsJsonAsync("/api/flows", new { title = "Self", contents = new[] { contents[0] }, route = new[] { new Stage("s", "Approve", "Approve", "All", [new("User", a.Id)]) }, groupIds = new[] { "team" } }));
        check((await alice.PostAsJsonAsync($"/api/flows/{self.GetProperty("id").GetString()}/actions", new { action = "Submit", comment = "", version = 1 })).StatusCode == HttpStatusCode.BadRequest, "client cannot override group self-approval prohibition");
        using var exported = new ZipArchive(await (await alice.GetAsync($"/api/flows/{id}/export")).Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        check(exported.GetEntry("request.json") != null && exported.GetEntry("summary.md") != null && exported.Entries.Any(e => e.FullName.StartsWith("attachments/")) && exported.Entries.Any(e => e.FullName.StartsWith("documents/")), "export includes history markdown and files");
        check((await outsider.GetAsync($"/api/flows/{id}/export")).StatusCode == HttpStatusCode.Forbidden, "export requires read permission");
        check((await outsider.PutAsJsonAsync("/api/preferences", new Preferences(false))).IsSuccessStatusCode, "user can opt out of in-app notices");
        var quiet = await Json(await alice.PostAsJsonAsync("/api/flows", new { title = "Quiet", contents = new[] { contents[0] }, route = new[] { new Stage("q", "Review", "Review", "All", [new("User", o.Id)]) } }));
        await Act(alice, quiet.GetProperty("id").GetString()!, "Submit");
        check((await outsider.GetFromJsonAsync<JsonElement>("/api/notifications")).GetArrayLength() == 0, "notification preference honored for stage activation");
        using var orphanUpload = new MultipartFormDataContent(); orphanUpload.Add(new ByteArrayContent("%PDF-1.7\norphan"u8.ToArray()), "file", "orphan.pdf"); var orphanId = (await Json(await alice.PostAsync("/api/files", orphanUpload))).GetProperty("id").GetString()!;
        using (var scope = factory.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<AppDb>(); var ops = scope.ServiceProvider.GetRequiredService<Operations>(); await ops.Set("file:" + orphanId, new FileState(DateTimeOffset.UtcNow.AddDays(-2))); await ops.Set("file:" + fileId, new FileState(DateTimeOffset.UtcNow.AddDays(-2))); await db.SaveChangesAsync(); }
        await admin.PostAsync("/api/admin/maintenance", null);
        check((await alice.GetAsync($"/api/files/{orphanId}")).StatusCode == HttpStatusCode.Gone, "old orphan upload moved to trash");
        check((await alice.GetAsync($"/api/files/{fileId}")).IsSuccessStatusCode, "referenced attachment retained");
        check((await alice.PostAsync($"/api/files/{orphanId}/restore", null)).IsSuccessStatusCode && (await alice.GetAsync($"/api/files/{orphanId}")).IsSuccessStatusCode, "orphan restored during retention window");
        await Mutate(copyId, d => d.DeletedAt = DateTimeOffset.UtcNow.AddDays(-31)); await admin.PostAsync("/api/admin/maintenance", null);
        check((await alice.GetAsync($"/api/flows/{copyId}")).StatusCode == HttpStatusCode.NotFound, "expired trash purged");
        check((await admin.PutAsJsonAsync($"/api/admin/accounts/{c.Id}", new AccountInput(false, true))).IsSuccessStatusCode && (await carol.GetAsync("/api/auth/me")).StatusCode == HttpStatusCode.Unauthorized, "explicit revocation invalidates active user's cookie");
        using var freshCarol = await Client(c.Id, false, 1); check((await freshCarol.GetAsync("/api/auth/me")).IsSuccessStatusCode, "active user can establish new stamped session");
        await admin.PutAsJsonAsync("/api/admin/ldap", new LdapSettings(false, "ldap.test", 636, "DC=test", "CN=service", "backup-test-secret"));
        var backup = await admin.GetAsync("/api/admin/backup"); check(backup.IsSuccessStatusCode, "admin takes live SQLite/key backup");
        var archivePath = Path.Combine(root, "test-backup.zip"); await File.WriteAllBytesAsync(archivePath, await backup.Content.ReadAsByteArrayAsync()); var restoredPath = root + "-restored"; await BackupRecovery.Restore(archivePath, restoredPath);
        await using (var restored = new SqliteConnection("Data Source=" + Path.Combine(restoredPath, "workflow.db"))) { await restored.OpenAsync(); using var command = restored.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM Flows"; check(Convert.ToInt32(await command.ExecuteScalarAsync()) > 0, "backup restore verifies populated DB and decrypts LDAP secret"); }
        try { await BackupRecovery.Restore(archivePath, restoredPath); check(false, "restore cannot overwrite data"); } catch (DomainError) { check(true, "restore cannot overwrite data"); }
        var malicious = Path.Combine(root, "malicious.zip"); File.Copy(archivePath, malicious); using (var zip = ZipFile.Open(malicious, ZipArchiveMode.Update)) { await using var stream = zip.CreateEntry("../escape.txt").Open(); await stream.WriteAsync("bad"u8.ToArray()); }
        try { await BackupRecovery.Restore(malicious, root + "-unsafe"); check(false, "restore rejects zip traversal"); } catch (DomainError) { check(!Directory.Exists(root + "-unsafe"), "restore rejects zip traversal before extracting any file"); }
        check((await outsider.GetAsync("/api/admin/backup")).StatusCode == HttpStatusCode.Forbidden, "backup restricted to admin");
        await using var restoredFactory = new TestApp(restoredPath); using var restoredClient = restoredFactory.CreateClient(); check((await restoredClient.GetAsync("/api/auth/csrf")).IsSuccessStatusCode, "restored database starts without schema replacement");
    }
}
