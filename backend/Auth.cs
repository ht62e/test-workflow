using System.DirectoryServices.Protocols;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Workflow;

public sealed record LdapSettings(bool Enabled = false, string Host = "", int Port = 636, string BaseDn = "", string BindDn = "", string BindPassword = "", string UserAttribute = "sAMAccountName", string NameAttribute = "displayName");
public sealed class DirectoryAuth(AppDb db, IDataProtectionProvider protection, Operations operations)
{
    private readonly IDataProtector protector = protection.CreateProtector("Workflow.Ldap.v1");
    public async Task<LdapSettings> Get() => (await db.Settings.FindAsync("ldap")) is { } s ? Json.Read<LdapSettings>(s.Payload) : new();
    public async Task Save(LdapSettings input)
    {
        Engine.Require(input.Port is > 0 and <= 65535 && input.Host.Length <= 253, "LDAPホスト・ポートが不正です。");
        Engine.Require(Regex.IsMatch(input.UserAttribute, "^[a-zA-Z][a-zA-Z0-9-]*$") && Regex.IsMatch(input.NameAttribute, "^[a-zA-Z][a-zA-Z0-9-]*$"), "LDAP属性名が不正です。");
        if (input.Enabled) Engine.Require(!string.IsNullOrWhiteSpace(input.Host) && !string.IsNullOrWhiteSpace(input.BaseDn) && !string.IsNullOrWhiteSpace(input.BindDn), "LDAPの接続設定を入力してください。");
        var old = await Get();
        var value = input with { BindPassword = string.IsNullOrEmpty(input.BindPassword) ? old.BindPassword : protector.Protect(input.BindPassword) };
        var row = await db.Settings.FindAsync("ldap");
        if (row == null) db.Settings.Add(new() { Payload = Json.Write(value) }); else row.Payload = Json.Write(value);
        await db.SaveChangesAsync();
    }
    public static string Escape(string input) => input.Replace("\\", "\\5c").Replace("*", "\\2a").Replace("(", "\\28").Replace(")", "\\29").Replace("\0", "\\00");
    private static LdapConnection Connect(LdapSettings s, NetworkCredential credential)
    {
        var connection = new LdapConnection(new LdapDirectoryIdentifier(s.Host, s.Port), credential, AuthType.Basic) { Timeout = TimeSpan.FromSeconds(10) };
        connection.SessionOptions.ProtocolVersion = 3;
        connection.SessionOptions.SecureSocketLayer = true; // OS certificate trust validation stays enabled.
        connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
        return connection;
    }
    public async Task<Person?> Authenticate(string login, string password)
    {
        var s = await Get();
        if (!s.Enabled || string.IsNullOrEmpty(password)) return null;
        try
        {
            using var search = Connect(s, new(s.BindDn, protector.Unprotect(s.BindPassword)));
            search.Bind();
            var result = (SearchResponse)search.SendRequest(new SearchRequest(s.BaseDn, $"({s.UserAttribute}={Escape(login)})", SearchScope.Subtree, s.NameAttribute) { SizeLimit = 2 });
            if (result.Entries.Count != 1) return null;
            var entry = result.Entries[0];
            using var userBind = Connect(s, new(entry.DistinguishedName, password));
            userBind.Bind();
            var person = await db.People.SingleOrDefaultAsync(p => p.Login == login);
            if (person != null && person.AuthenticationSource != "Ldap") return null;
            if (person != null && (await operations.Account(person.Id)).Disabled) return null;
            var name = entry.Attributes[s.NameAttribute]?[0]?.ToString() ?? login;
            if (person == null) { person = new() { Login = login, Name = name }; db.People.Add(person); }
            else person.Name = name;
            await db.SaveChangesAsync();
            return person;
        }
        catch (LdapException) { return null; }
        catch (DirectoryOperationException) { return null; }
    }
}
