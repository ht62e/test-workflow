using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Workflow;

public static class LocalUserChecks
{
    public static async Task Run(WebApplicationFactory<ApiMarker> factory, HttpClient admin, HttpClient reviewer,
        string ldapId, Func<HttpClient, Task> csrf, Action<bool, string> check)
    {
        const string users = "/api/admin/local-users";
        const string login = "local-test";
        const string firstPassword = "Local test password 1";
        const string newPassword = "Local test password 2";
        var input = new LocalUserInput(" LOCAL-TEST ", "Local reviewer", firstPassword);
        check((await reviewer.PostAsJsonAsync(users, input)).StatusCode == HttpStatusCode.Forbidden, "local account creation requires admin");
        check((await admin.PostAsJsonAsync(users, input with { Password = "short" })).StatusCode == HttpStatusCode.BadRequest, "local account requires a valid password");

        using var created = await admin.PostAsJsonAsync(users, input);
        var person = (await created.Content.ReadFromJsonAsync<Person>())!;
        var id = person.Id;
        var path = $"{users}/{id}";
        check(created.StatusCode == HttpStatusCode.Created && person.Login == login && !person.IsAdmin
            && !(await created.Content.ReadAsStringAsync()).Contains("password", StringComparison.OrdinalIgnoreCase), "local creation normalizes login and returns no credentials or admin privilege");
        check((await admin.PostAsJsonAsync(users, input)).StatusCode == HttpStatusCode.Conflict
            && (await admin.PostAsJsonAsync(users, input with { Login = "reviewer" })).StatusCode == HttpStatusCode.Conflict, "login IDs are unique across local and LDAP accounts");
        check((await admin.PutAsJsonAsync($"{users}/{ldapId}", input)).StatusCode == HttpStatusCode.Forbidden
            && (await admin.DeleteAsync($"{users}/admin")).StatusCode == HttpStatusCode.Forbidden, "local CRUD cannot edit LDAP or remove the built-in administrator");
        check((await reviewer.PutAsJsonAsync(path, input)).StatusCode == HttpStatusCode.Forbidden
            && (await reviewer.DeleteAsync(path)).StatusCode == HttpStatusCode.Forbidden, "local edit and delete require admin");

        async Task<JsonElement> DirectoryPerson(string personId)
        {
            var directory = await admin.GetFromJsonAsync<JsonElement>("/api/directory");
            return directory.GetProperty("people").EnumerateArray().Single(p => p.GetProperty("id").GetString() == personId);
        }
        check((await DirectoryPerson(id)).GetProperty("authenticationSource").GetString() == "Local"
            && (await DirectoryPerson(ldapId)).GetProperty("authenticationSource").GetString() == "Ldap"
            && (await DirectoryPerson("admin")).GetProperty("authenticationSource").GetString() == "BuiltIn", "directory distinguishes local, LDAP, and built-in users");

        using var local = factory.CreateClient(new() { HandleCookies = true });
        await csrf(local);
        Task<HttpResponseMessage> LogIn(string user, string password) => local.PostAsJsonAsync("/api/auth/login", new { login = user, password });
        check((await LogIn(login, firstPassword)).IsSuccessStatusCode, "local user signs in with LDAP disabled");
        check((await admin.PutAsJsonAsync(path, input with { Name = "Renamed reviewer", Password = "" })).IsSuccessStatusCode
            && (await local.GetFromJsonAsync<Person>("/api/auth/me"))?.Name == "Renamed reviewer", "display-name edit preserves the local session and password");

        const string newLogin = "local-renamed";
        check((await admin.PutAsJsonAsync(path, input with { Login = newLogin, Name = "Renamed reviewer", Password = newPassword })).IsSuccessStatusCode
            && (await local.GetAsync("/api/auth/me")).StatusCode == HttpStatusCode.Unauthorized, "credential edits revoke existing sessions");
        await csrf(local);
        check((await LogIn(login, firstPassword)).StatusCode == HttpStatusCode.Unauthorized
            && (await LogIn(newLogin, firstPassword)).StatusCode == HttpStatusCode.Unauthorized
            && (await LogIn(newLogin, newPassword)).IsSuccessStatusCode, "only the updated credentials can sign in");

        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            db.Teams.Add(new Team { Id = "local-user-test", Name = "Local test", MemberIds = [id] });
            var ops = scope.ServiceProvider.GetRequiredService<Operations>();
            await ops.Set("group:local-user-test", new GroupRules([id]));
            await ops.Set("preferences:" + ldapId, new Preferences(DelegateId: id));
            await db.SaveChangesAsync();
        }
        check((await admin.DeleteAsync(path)).StatusCode == HttpStatusCode.NoContent
            && (await local.GetAsync("/api/auth/me")).StatusCode == HttpStatusCode.Unauthorized, "deleting a local account invalidates its active session");
        await csrf(local);
        check((await LogIn(newLogin, newPassword)).StatusCode == HttpStatusCode.Unauthorized
            && (await admin.PutAsJsonAsync($"/api/admin/accounts/{id}", new AccountInput(false))).StatusCode == HttpStatusCode.Gone, "deleted user cannot log in or be reactivated");
        var deleted = await DirectoryPerson(id);
        using var verification = factory.Services.CreateScope();
        var store = verification.ServiceProvider.GetRequiredService<AppDb>();
        var operations = verification.ServiceProvider.GetRequiredService<Operations>();
        check(deleted.GetProperty("deleted").GetBoolean() && deleted.GetProperty("authenticationSource").GetString() == "Local"
            && (await store.People.FindAsync(id)) is { Name: "Renamed reviewer", PasswordHash: null }, "deletion clears the password hash and retains identity for history");
        check((await store.Teams.FindAsync("local-user-test"))!.MemberIds.Count == 0
            && (await operations.Rules("local-user-test")).ManagerIds.Count == 0
            && (await operations.Preference(ldapId)).DelegateId == null, "deleted users are removed from groups and delegation settings");
    }
}
