using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Workflow;

public sealed record LocalUserInput(string? Login, string? Name, string? Password = null);

public static class LocalUserEndpoints
{
    public static void MapLocalUsers(this RouteGroupBuilder admin)
    {
        var users = admin.MapGroup("/local-users");
        users.MapPost("", Create);
        users.MapPut("/{id}", Edit);
        users.MapDelete("/{id}", Delete);
    }

    private static async Task<IResult> Create(LocalUserInput input, AppDb db, PasswordHasher<Person> hasher)
    {
        var (login, name) = await ValidateIdentity(input, db);
        var password = RequiredPassword(input.Password);
        var person = new Person { Login = login, Name = name };
        person.PasswordHash = hasher.HashPassword(person, password);
        db.People.Add(person);
        db.Settings.Add(new Setting { Id = "account:" + person.Id, Payload = Json.Write(new AccountState()) });
        await db.SaveChangesAsync();
        return Results.Json(person, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> Edit(string id, LocalUserInput input, AppDb db, Operations ops, PasswordHasher<Person> hasher)
    {
        var (person, account) = await FindLocalUser(id, db, ops);
        var (login, name) = await ValidateIdentity(input, db, id);
        var loginChanged = person.Login != login;
        var passwordChanged = !string.IsNullOrEmpty(input.Password);
        if (passwordChanged) person.PasswordHash = hasher.HashPassword(person, RequiredPassword(input.Password));
        person.Login = login;
        person.Name = name;
        if (passwordChanged || loginChanged) {
            await ops.Set("account:" + id, account with { Stamp = account.Stamp + 1 });
        }
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Delete(string id, AppDb db, Operations ops)
    {
        var (person, account) = await FindLocalUser(id, db, ops);
        // Keep the person ID and name so workflow history can still resolve its participants.
        person.PasswordHash = null;
        await ops.Set("account:" + id, account with {
            Disabled = true, Stamp = account.Stamp + 1, DeletedAt = DateTimeOffset.UtcNow
        });
        foreach (var team in await db.Teams.ToListAsync()) {
            if (!team.MemberIds.Remove(id)) continue;
            var rules = await ops.Rules(team.Id);
            if (rules.ManagerIds.Remove(id)) await ops.Set("group:" + team.Id, rules);
        }
        foreach (var row in await db.Settings.Where(s => s.Id.StartsWith("preferences:")).ToListAsync()) {
            var preferences = Json.Read<Preferences>(row.Payload);
            if (preferences.DelegateId == id) {
                row.Payload = Json.Write(preferences with { DelegateId = null, DelegateFrom = null, DelegateUntil = null });
            }
        }
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<(Person Person, AccountState Account)> FindLocalUser(string id, AppDb db, Operations ops)
    {
        var person = await db.People.FindAsync(id) ?? throw new DomainError("ユーザーが見つかりません。", 404);
        var account = await ops.Account(id);
        Engine.Require(account.DeletedAt == null, "削除済みのユーザーです。", 410);
        Engine.Require(person.AuthenticationSource == "Local" && !person.IsAdmin, "ローカルユーザーのみ変更できます。", 403);
        return (person, account);
    }

    private static async Task<(string Login, string Name)> ValidateIdentity(LocalUserInput input, AppDb db, string? currentId = null)
    {
        var login = input.Login?.Trim().ToLowerInvariant() ?? "";
        var name = input.Name?.Trim() ?? "";
        Engine.Require(login.Length is > 0 and <= 100 && login != "admin" && name.Length is > 0 and <= 100, "ユーザーIDと表示名を1〜100文字で入力してください。");
        Engine.Require(!await db.People.AnyAsync(p => p.Login == login && p.Id != currentId), "このIDは登録済みです。", 409);
        return (login, name);
    }

    private static string RequiredPassword(string? password)
    {
        Engine.Require(password is { Length: >= 12 and <= 200 } && !string.IsNullOrWhiteSpace(password), "パスワードは12〜200文字で入力してください。");
        return password!;
    }
}
