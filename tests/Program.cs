using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Workflow;

var passed = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL: " + name); Console.WriteLine("PASS: " + name); passed++; }
void Denied(Action action, int status, string name) { try { action(); throw new Exception("Expected rejection: " + name); } catch (DomainError e) { Check(e.Status == status, name); } }
var people = new List<Person> { new() { Id = "a", Name = "Alice" }, new() { Id = "b", Name = "Bob" }, new() { Id = "c", Name = "Carol" } };
var groups = new List<Team> { new() { Id = "g", Name = "Design", MemberIds = ["a", "b"] } };
FlowData Draft(string rule = "All", string kind = "Approve") => new() { Title = "Request", Contents = [new("c", "Markdown", "Memo", "Hello", null)], Route = [new("s", "Approval", kind, rule, [new("Group", "g"), new("User", "a")])] };
var flow = new Flow { OwnerId = "c" }; var data = Draft();
Engine.Submit(flow, data, "c", people, groups);
Check(data.Runs[0].Assignees.Count == 2, "group expansion deduplicates members");
groups[0].MemberIds.Add("c"); Check(!data.Runs[0].Assignees.Contains("c"), "submission freezes membership");
Denied(() => Engine.Act(flow, data, "c", "Accept", ""), 403, "non-assignee cannot approve");
Engine.Act(flow, data, "a", "Accept", "ok"); Check(data.Status == "Pending", "AND waits for everyone");
Denied(() => Engine.Act(flow, data, "a", "Accept", ""), 409, "duplicate response rejected");
Engine.Act(flow, data, "b", "Accept", "ok"); Check(data.Status == "Completed", "AND completes after all responses");
Denied(() => Engine.Act(flow, data, "b", "Return", "why"), 409, "terminal flow cannot change");
data = Draft("Any"); Engine.Submit(flow, data, "c", people, groups); Engine.Act(flow, data, "a", "Accept", ""); Check(data.Status == "Completed", "OR completes with one response");
data = Draft(); Engine.Submit(flow, data, "c", people, groups);
Denied(() => Engine.Act(flow, data, "a", "Return", ""), 400, "return requires reason");
Engine.Act(flow, data, "a", "Return", "revise"); Engine.Submit(flow, data, "c", people, groups);
Check(data.Revision == 2 && data.Runs[0].Decisions.Count == 0 && data.History.Count == 3, "resubmission resets responses and retains history");
Engine.Act(flow, data, "c", "Recall", ""); Check(data.Status == "Recalled", "owner can recall");
Engine.Submit(flow, data, "c", people, groups); Engine.Act(flow, data, "b", "Reject", "No"); Check(data.Status == "Rejected", "rejection is terminal");
Denied(() => Engine.Submit(flow, data, "c", people, groups), 409, "rejected flow cannot resubmit");
data = Draft("All", "Circulate"); Engine.Submit(flow, data, "c", people, groups);
Denied(() => Engine.Act(flow, data, "a", "Reject", "No"), 400, "circulation only supports acknowledgement");
Engine.Act(flow, data, "a", "Accept", "Read"); Check(data.Status == "Pending", "AND circulation waits for all readers");
Engine.Act(flow, data, "b", "Accept", "Read"); Engine.Act(flow, data, "c", "Accept", "Read"); Check(data.Status == "Completed", "circulation completes");
Check(Policy.Visible(new("Groups", ["g"]), "a", groups) && !Policy.Visible(new("Groups", ["g"]), "outsider", groups), "generic audience enforces group scope");
Check(DirectoryAuth.Escape("a*)(uid=*)") == "a\\2a\\29\\28uid=\\2a\\29", "LDAP filter injection escaped");

var testDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts", "checks-" + Guid.NewGuid().ToString("N")));
await using var factory = new TestApp(testDir);
using var client = factory.CreateClient(new() { HandleCookies = true });
var manifestResponse = await client.GetAsync("/manifest.webmanifest");
Check(manifestResponse.IsSuccessStatusCode && manifestResponse.Content.Headers.ContentType?.MediaType == "application/manifest+json", "PWA manifest served with correct content type");
Check(manifestResponse.Headers.CacheControl?.NoStore == true, "PWA manifest can refresh after deployment");
var workerResponse = await client.GetAsync("/sw.js");
Check(workerResponse.IsSuccessStatusCode && workerResponse.Headers.CacheControl?.NoStore == true && workerResponse.Headers.GetValues("Service-Worker-Allowed").Single() == "/", "service worker served at root without stale HTTP cache");
Check((await workerResponse.Content.ReadAsStringAsync()).Contains("orbit-pwa-public-") && !(await workerResponse.Content.ReadAsStringAsync()).Contains("__ORBIT_PWA_VERSION__"), "published worker contains stamped build version");
Check((await client.GetAsync("/offline.html")).IsSuccessStatusCode && (await client.GetAsync("/icons/icon-192.png")).IsSuccessStatusCode && (await client.GetAsync("/icons/icon-512.png")).IsSuccessStatusCode, "public offline page and install icons available without login");
Check((await client.GetAsync("/icons/not-present.png")).StatusCode == HttpStatusCode.NotFound, "missing PWA icon never falls back to application HTML");
Check(workerResponse.Headers.GetValues("Content-Security-Policy").Single().Contains("worker-src 'self'"), "security policy permits same-origin service worker");
Check((await client.GetAsync("/api/flows")).StatusCode == HttpStatusCode.Unauthorized, "API requires authentication");
Check((await client.PostAsJsonAsync("/api/auth/login", new { login = "admin", password = "admin" })).StatusCode == HttpStatusCode.BadRequest, "login requires CSRF token");
async Task Csrf(HttpClient c) { using var j = JsonDocument.Parse(await c.GetStringAsync("/api/auth/csrf")); c.DefaultRequestHeaders.Remove("X-CSRF-TOKEN"); c.DefaultRequestHeaders.Add("X-CSRF-TOKEN", j.RootElement.GetProperty("token").GetString()); }
await Csrf(client);
var loginResult = await client.PostAsJsonAsync("/api/auth/login", new { login = "admin", password = "admin" });
Check(loginResult.IsSuccessStatusCode, "built-in admin login succeeds"); await Csrf(client);
var createPerson = await client.PostAsJsonAsync("/api/admin/people", new { login = "reviewer", name = "Reviewer" });
var reviewer = (await createPerson.Content.ReadFromJsonAsync<Person>())!;
Check(createPerson.IsSuccessStatusCode && reviewer.PasswordHash == null, "user preprovisioning never exposes password hashes");
var draftBody = new { title = "API check", contents = new[] { new ContentItem("note", "Markdown", "Memo", "# Test", null) }, route = new[] { new Stage("step", "Review", "Review", "All", [new("User", reviewer.Id)]) }, version = 0 };
var created = await client.PostAsJsonAsync("/api/flows", draftBody); var result = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
Check(created.IsSuccessStatusCode, "draft persisted through API"); var id = result.GetProperty("id").GetString();
var submitted = await client.PostAsJsonAsync($"/api/flows/{id}/actions", new { action = "Submit", comment = "", version = 1 });
Check(submitted.IsSuccessStatusCode, "submission succeeds");
Check((await client.PutAsJsonAsync($"/api/flows/{id}", draftBody)).StatusCode == HttpStatusCode.Conflict, "stale version rejected");
Check((await client.PostAsJsonAsync($"/api/flows/{id}/actions", new { action = "Accept", comment = "", version = 2 })).StatusCode == HttpStatusCode.Forbidden, "admin cannot bypass assignee checks");
using var reviewerClient = factory.CreateClient(new() { HandleCookies = true });
using (var scope = factory.Services.CreateScope()) {
    var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
    var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, reviewer.Id), new Claim(ClaimTypes.Name, "Reviewer"), new Claim(ClaimTypes.Role, "User") }, CookieAuthenticationDefaults.AuthenticationScheme));
    // Test host issues an ordinary protected cookie, without adding a production auth bypass.
    var cookie = options.TicketDataFormat.Protect(new AuthenticationTicket(principal, new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, CookieAuthenticationDefaults.AuthenticationScheme));
    reviewerClient.DefaultRequestHeaders.Add("Cookie", "Orbit.Session=" + cookie);
}
await Csrf(reviewerClient);
Check((await reviewerClient.GetAsync("/api/admin/ldap")).StatusCode == HttpStatusCode.Forbidden, "non-admin cannot read LDAP settings");
await LocalUserChecks.Run(factory, client, reviewerClient, reviewer.Id, Csrf, Check);
Check((await reviewerClient.GetAsync($"/api/flows/{id}")).IsSuccessStatusCode, "assigned reviewer can read submitted flow");
var accepted = await reviewerClient.PostAsJsonAsync($"/api/flows/{id}/actions", new { action = "Accept", comment = "OK", version = 2 });
Check(accepted.IsSuccessStatusCode && (await accepted.Content.ReadAsStringAsync()).Contains("Completed"), "reviewer completes workflow through API");
var privateCreated = await client.PostAsJsonAsync("/api/flows", draftBody); var privateId = JsonDocument.Parse(await privateCreated.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();
Check((await reviewerClient.GetAsync($"/api/flows/{privateId}")).StatusCode == HttpStatusCode.Forbidden, "unsubmitted draft cannot be read by future reviewer");
Check((await reviewerClient.GetFromJsonAsync<JsonElement>("/api/flows")).GetArrayLength() == 1, "list endpoint filters inaccessible records");
Check((await reviewerClient.PostAsJsonAsync("/api/templates", new { name = "Forbidden", audience = new Audience("Global", []), route = draftBody.route })).StatusCode == HttpStatusCode.Forbidden, "only admin can publish global templates");
var groupResult = await client.PutAsJsonAsync("/api/admin/groups/test-team", new { name = "Test team", memberIds = new[] { "admin" } });
Check(groupResult.IsSuccessStatusCode, "group membership saved");
var templateResult = await client.PostAsJsonAsync("/api/templates", new { name = "Scoped", audience = new Audience("Groups", ["test-team"]), route = draftBody.route });
Check(templateResult.IsSuccessStatusCode, "group template saved");
Check((await reviewerClient.GetFromJsonAsync<JsonElement>("/api/templates")).GetArrayLength() == 0, "template invisible outside audience");
using var form = new MultipartFormDataContent(); form.Add(new ByteArrayContent("%PDF-1.7\n%%EOF"u8.ToArray()), "file", "test.pdf");
var uploaded = await client.PostAsync("/api/files", form); var fileId = JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();
Check(uploaded.IsSuccessStatusCode, "PDF uploaded through protected API");
var pdfResponse = await client.GetAsync($"/api/files/{fileId}");
Check(pdfResponse.IsSuccessStatusCode && pdfResponse.Content.Headers.ContentType?.MediaType == "application/pdf" && (await pdfResponse.Content.ReadAsByteArrayAsync()).AsSpan().StartsWith("%PDF-"u8), "owner can preview uploaded PDF with correct content type and bytes");
var unsupported = await client.PostAsJsonAsync("/api/flows", new { title = "Unsupported attachment", contents = new[] { new ContentItem("unsupported", "Unsupported", "Test", null, fileId) }, route = draftBody.route });
Check(unsupported.StatusCode == HttpStatusCode.BadRequest, "attachment kinds are limited to Markdown and PDF");
Check((await reviewerClient.GetAsync($"/api/files/{fileId}")).StatusCode == HttpStatusCode.Forbidden, "unattached file cannot be read by another user");
var stolen = await reviewerClient.PostAsJsonAsync("/api/flows", new { title = "Stolen", contents = new[] { new ContentItem("f", "Pdf", "Test", null, fileId) }, route = draftBody.route });
Check(stolen.StatusCode == HttpStatusCode.Forbidden, "cannot attach another user's file by guessing ID");
using var badForm = new MultipartFormDataContent(); badForm.Add(new ByteArrayContent("<script>alert(1)</script>"u8.ToArray()), "file", "fake.pdf");
Check((await client.PostAsync("/api/files", badForm)).StatusCode == HttpStatusCode.BadRequest, "file signature validated independently of extension");
using var imageForm = new MultipartFormDataContent(); imageForm.Add(new ByteArrayContent(await client.GetByteArrayAsync("/icons/icon-192.png")), "file", "image.pdf");
Check((await client.PostAsync("/api/files", imageForm)).StatusCode == HttpStatusCode.BadRequest, "valid image renamed as PDF cannot be uploaded");
var ldapSettings = new LdapSettings(false, "ldap.example.test", 636, "DC=example", "CN=service", "test-secret");
Check((await client.PutAsJsonAsync("/api/admin/ldap", ldapSettings)).IsSuccessStatusCode, "LDAP settings persisted");
Check(!(await client.GetStringAsync("/api/admin/ldap")).Contains("test-secret"), "LDAP API never returns stored secret");
using (var scope = factory.Services.CreateScope()) {
    var db = scope.ServiceProvider.GetRequiredService<AppDb>();
    Check(!(await db.Settings.FindAsync("ldap"))!.Payload.Contains("test-secret"), "LDAP secret encrypted at rest");
}
using (var scope1 = factory.Services.CreateScope()) using (var scope2 = factory.Services.CreateScope()) {
    var db1 = scope1.ServiceProvider.GetRequiredService<AppDb>(); var db2 = scope2.ServiceProvider.GetRequiredService<AppDb>();
    var f1 = await db1.Flows.FindAsync(id); var f2 = await db2.Flows.FindAsync(id); f1!.Version++; f2!.Version++;
    await db1.SaveChangesAsync(); try { await db2.SaveChangesAsync(); throw new Exception("Missing concurrency check"); } catch (DbUpdateConcurrencyException) { Check(true, "database rejects concurrent lost updates"); }
}
Check((await client.PostAsync("/api/auth/logout", null)).IsSuccessStatusCode, "logout succeeds through API");
Check((await client.GetAsync("/api/auth/me")).StatusCode == HttpStatusCode.Unauthorized, "logout clears authenticated session");
await OperationsChecks.Run(Check);
Console.WriteLine($"\n{passed} checks passed. Test database: {testDir}");
sealed class TestApp(string path) : WebApplicationFactory<ApiMarker> {
    protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.UseContentRoot(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../backend"))).UseEnvironment("Development").UseSetting("DataDirectory", path).UseSetting("Logging:LogLevel:Default", "Warning");
}
