using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.DataProtection;

namespace Workflow;

public static class BackupRecovery
{
    // Offline recovery into a new directory: never overwrites a running or existing database.
    public static async Task Restore(string archive, string destination)
    {
        destination = Path.GetFullPath(destination);
        Engine.Require(!Directory.Exists(destination) && !File.Exists(destination), "復元先は存在しない新しいディレクトリを指定してください。");
        using var zip = ZipFile.OpenRead(Path.GetFullPath(archive));
        Engine.Require(zip.GetEntry("workflow.db") != null && zip.GetEntry("manifest.json") != null && zip.Entries.Any(e => e.FullName.StartsWith("keys/") && e.FullName.EndsWith(".xml")), "DB・暗号鍵・manifestが揃ったバックアップが必要です。");
        Engine.Require(zip.Entries.Sum(e => e.Length) <= 2L * 1024 * 1024 * 1024 && zip.Entries.Select(e => e.FullName).Distinct().Count() == zip.Entries.Count, "バックアップのサイズまたは重複エントリーが不正です。");
        foreach (var entry in zip.Entries) Engine.Require(entry.FullName is "workflow.db" or "manifest.json" || Regex.IsMatch(entry.FullName, "^keys/[a-zA-Z0-9-]+\\.xml$"), "許可されていない復元パスがあります。");
        Directory.CreateDirectory(destination); Directory.CreateDirectory(Path.Combine(destination, "keys"));
        foreach (var entry in zip.Entries) { await using var source = entry.Open(); await using var target = new FileStream(Path.Combine(destination, entry.FullName), FileMode.CreateNew); await source.CopyToAsync(target); }
        await using var db = new SqliteConnection("Data Source=" + Path.Combine(destination, "workflow.db") + ";Mode=ReadWrite"); await db.OpenAsync();
        using var check = db.CreateCommand(); check.CommandText = "PRAGMA integrity_check";
        Engine.Require((await check.ExecuteScalarAsync())?.ToString() == "ok", "SQLite整合性検査に失敗しました。復元先を運用に使用しないでください。");
        var provider = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(destination, "keys")), b => b.SetApplicationName("OrbitWorkflow"));
        using var settings = db.CreateCommand(); settings.CommandText = "SELECT Payload FROM Settings WHERE Id='ldap'";
        if (await settings.ExecuteScalarAsync() is string payload && Json.Read<LdapSettings>(payload).BindPassword is { Length: > 0 } secret) provider.CreateProtector("Workflow.Ldap.v1").Unprotect(secret);
        Console.WriteLine("DB整合性・LDAP秘密情報の復号を確認しました。復元先: " + destination);
        Console.WriteLine("DataDirectoryをこのディレクトリへ変更して起動してください。DPAPI利用時は同じWindowsアカウント・端末で実行してください。");
    }
}
