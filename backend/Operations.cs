using System.Security.Claims;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Workflow;

public sealed record AccountState(bool Disabled = false, int Stamp = 0, DateTimeOffset? DeletedAt = null);
public sealed record GroupRules(List<string> ManagerIds, bool ForbidSelfApproval = false);
public sealed record Preferences(bool Notifications = true, string? DelegateId = null, DateTimeOffset? DelegateFrom = null, DateTimeOffset? DelegateUntil = null);
public sealed record Notice(string Id, string UserId, string FlowId, string Title, string Message, DateTimeOffset At, bool Read = false);
public sealed record FileState(DateTimeOffset CreatedAt, DateTimeOffset? DeletedAt = null);
public sealed record TemplateRevision(int Version, string Name, Audience Audience, List<Stage> Route, bool ForbidSelfApproval, string ActorId, DateTimeOffset At);
public sealed record VersionInput(int Version);
public sealed record CommentInput(int Version, string Text, string? ContentId = null);
public sealed record ReassignInput(int Version, string FromId, string ToId, string Reason);
public sealed record GroupManageInput(string Name, List<string> MemberIds, List<string> ManagerIds, bool ForbidSelfApproval, string? Expected = null);
public sealed record TemplateEditInput(int Version, string Name, Audience Audience, List<Stage> Route, bool ForbidSelfApproval);
public sealed record AccountInput(bool Disabled, bool RevokeSessions = false);

// New metadata uses the existing Settings table so deployed SQLite databases remain readable.
// Each aggregate row uses optimistic concurrency and the workflow version guards all workflow mutations.
public sealed class Operations(AppDb db)
{
    public static string User(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    public async Task<T> Get<T>(string key, T fallback) => await db.Settings.FindAsync(key) is { } row ? Json.Read<T>(row.Payload) : fallback;
    public async Task Set<T>(string key, T value)
    {
        var row = await db.Settings.FindAsync(key);
        if (row == null) db.Settings.Add(new() { Id = key, Payload = Json.Write(value) }); else row.Payload = Json.Write(value);
    }
    public Task<AccountState> Account(string id) => Get("account:" + id, new AccountState());
    public Task<GroupRules> Rules(string id) => Get("group:" + id, new GroupRules([]));
    public Task<Preferences> Preference(string id) => Get("preferences:" + id, new Preferences());
    public async Task<bool> Manages(string groupId, HttpContext c) => c.User.IsInRole("Admin") || (await Rules(groupId)).ManagerIds.Contains(User(c));
    public async Task<bool> CanRead(Flow f, HttpContext c)
    {
        if (Policy.CanRead(f, User(c))) return true;
        foreach (var id in f.Data().GroupIds) if (await Manages(id, c)) return true;
        return false;
    }
    public async Task<Flow> Read(string id, HttpContext c, bool trash = false)
    {
        var f = await db.Flows.FindAsync(id) ?? throw new DomainError("申請が見つかりません。", 404);
        Engine.Require(await CanRead(f, c), "閲覧権限がありません。", 403);
        Engine.Require(trash || f.Data().DeletedAt == null, "この申請はごみ箱にあります。", 410);
        return f;
    }
    public static object View(Flow f) => new { f.Id, f.OwnerId, f.Version, f.UpdatedAt, Data = f.Data() };
    public static void Version(Flow f, int version) => Engine.Require(f.Version == version, "他の操作で更新されました。再読み込みしてください。", 409);
    public static void Touch(Flow f, FlowData d) { f.Payload = Json.Write(d); f.Version++; f.UpdatedAt = DateTimeOffset.UtcNow; }
    public async Task<bool> Active(string id) => await db.People.AnyAsync(p => p.Id == id) && !(await Account(id)).Disabled;
    public async Task Notify(IEnumerable<string> users, Flow f, string message, string? dedupe = null)
    {
        foreach (var user in users.Distinct())
        {
            if (!await Active(user) || !(await Preference(user)).Notifications) continue;
            var id = "notice:" + (dedupe == null ? Guid.NewGuid().ToString("N") : $"{dedupe}:{user}");
            if (await db.Settings.FindAsync(id) != null) continue;
            var notice = new Notice(id, user, f.Id, f.Data().Title, message, DateTimeOffset.UtcNow);
            db.Settings.Add(new() { Id = id, Payload = Json.Write(notice) });
        }
    }
    public static IEnumerable<string> Waiting(FlowData d) => d.Status == "Pending" ? d.Runs[d.CurrentStage].Assignees.Where(id => !d.Runs[d.CurrentStage].Decisions.Any(a => a.UserId == id)) : [];
    public async Task ApplyDelegates(Flow f, FlowData d)
    {
        foreach (var id in Waiting(d).ToList()) {
            var p = await Preference(id);
            if (p.DelegateId == null || p.DelegateFrom > DateTimeOffset.UtcNow || p.DelegateUntil <= DateTimeOffset.UtcNow) continue;
            Reassign(f, d, id, p.DelegateId, id, "登録された不在期間による代理割当");
            Engine.Require(await Active(p.DelegateId), "代理担当者が無効です。");
        }
    }
    public static void Reassign(Flow f, FlowData d, string from, string to, string actor, string reason)
    {
        Engine.Require(d.Status == "Pending" && d.DeletedAt == null, "処理中の申請だけ担当を変更できます。", 409);
        Engine.Require(!string.IsNullOrWhiteSpace(reason) && reason.Length <= 2000, "変更理由を入力してください。");
        var run = d.Runs[d.CurrentStage];
        Engine.Require(run.Assignees.Contains(from) && !run.Decisions.Any(a => a.UserId == from), "未回答の担当者を指定してください。", 409);
        Engine.Require(from != to && !run.Assignees.Contains(to), "既存の担当者には変更できません。");
        Engine.Require(!d.ForbidSelfApproval || to != f.OwnerId || run.Definition.Kind == "Circulate", "自己照査・自己承認は禁止されています。");
        d.Participants = d.Participants.Concat(run.Assignees).Append(to).Distinct().ToList();
        run.Assignees[run.Assignees.IndexOf(from)] = to;
        d.History.Add(new(actor, "Reassign", $"{from} → {to}：{reason}", d.Revision, DateTimeOffset.UtcNow, run.Definition.Name));
    }
    public async Task ApplyPolicy(FlowData d)
    {
        foreach (var g in d.GroupIds.Concat(d.Route.SelectMany(s => s.Targets).Where(t => t.Kind == "Group").Select(t => t.Id)).Distinct()) if ((await Rules(g)).ForbidSelfApproval) d.ForbidSelfApproval = true;
        if (d.TemplateId != null && d.TemplateVersion != null) {
            var revisions = await Get<List<TemplateRevision>>("template:" + d.TemplateId, []);
            var revision = revisions.SingleOrDefault(v => v.Version == d.TemplateVersion);
            Engine.Require(revision != null, "テンプレートの版が見つかりません。");
            if (revision!.ForbidSelfApproval) d.ForbidSelfApproval = true;
        }
    }
    public async Task ValidateGroups(List<string> ids, HttpContext c)
    {
        var groups = await db.Teams.ToListAsync();
        Engine.Require(ids.Count <= 20 && ids.Distinct().Count() == ids.Count, "グループ指定が不正です。");
        foreach (var id in ids) Engine.Require(groups.Any(g => g.Id == id && (g.MemberIds.Contains(User(c)) || c.User.IsInRole("Admin"))) || await Manages(id, c) && groups.Any(g => g.Id == id), "所属するグループを指定してください。", 403);
    }
    public async Task ValidateAudience(Audience a, HttpContext c)
    {
        Engine.Require(a.Kind is "Global" or "Groups", "公開範囲が不正です。");
        if (a.Kind == "Global") Engine.Require(c.User.IsInRole("Admin"), "全社公開は管理者のみです。", 403);
        else { Engine.Require(a.GroupIds.Count > 0, "公開先を選択してください。"); await ValidateGroups(a.GroupIds, c); }
    }
    public async Task<bool> CanEditTemplate(RouteTemplate t, HttpContext c)
    {
        if (c.User.IsInRole("Admin")) return true;
        if (t.Audience.Kind == "Global") return false;
        if (t.OwnerId != User(c)) { foreach (var id in t.Audience.GroupIds) if (!await Manages(id, c)) return false; }
        else { var groups = await db.Teams.ToListAsync(); if (!t.Audience.GroupIds.All(id => groups.Any(g => g.Id == id && g.MemberIds.Contains(User(c))))) return false; }
        return t.Audience.GroupIds.Count > 0;
    }
    public async Task SaveTemplateRevision(RouteTemplate t, string actor, bool forbid)
    {
        var revisions = await Get<List<TemplateRevision>>("template:" + t.Id, []);
        revisions.Add(new(t.Version, t.Name, t.Audience, t.Route, forbid, actor, DateTimeOffset.UtcNow));
        await Set("template:" + t.Id, revisions);
    }
    public async Task<object> TemplateView(RouteTemplate t, HttpContext c)
    {
        var revisions = await Get<List<TemplateRevision>>("template:" + t.Id, []);
        return new { t.Id, t.Name, t.OwnerId, t.Version, t.Audience, t.Route, ForbidSelfApproval = revisions.LastOrDefault()?.ForbidSelfApproval ?? false, CanEdit = await CanEditTemplate(t, c) };
    }
    public static IEnumerable<string> FileIds(FlowData d) => d.Contents.Concat(d.Submissions.SelectMany(s => s.Contents)).Select(c => c.FileId).OfType<string>().Distinct();
}

public static class OperationEndpoints
{
    public static void MapOperations(this RouteGroupBuilder api)
    {
        api.MapGet("/notifications", async (AppDb db, HttpContext c) => (await db.Settings.Where(s => s.Id.StartsWith("notice:")).ToListAsync()).Select(s => Json.Read<Notice>(s.Payload)).Where(n => n.UserId == Operations.User(c)).OrderByDescending(n => n.At).Take(200));
        api.MapPost("/notifications/{id}/read", async (string id, Operations ops, AppDb db, HttpContext c) => {
            var notice = await ops.Get<Notice?>(id, null) ?? throw new DomainError("通知がありません。", 404);
            Engine.Require(id.StartsWith("notice:") && notice.UserId == Operations.User(c), "通知の権限がありません。", 403);
            await ops.Set(id, notice with { Read = true }); await db.SaveChangesAsync(); return Results.NoContent();
        });
        api.MapGet("/preferences", async (Operations ops, HttpContext c) => await ops.Preference(Operations.User(c)));
        api.MapPut("/preferences", async (Preferences input, Operations ops, AppDb db, HttpContext c) => {
            if (input.DelegateId != null) Engine.Require(input.DelegateId != Operations.User(c) && await ops.Active(input.DelegateId) && input.DelegateFrom != null && input.DelegateUntil > input.DelegateFrom && input.DelegateUntil > DateTimeOffset.UtcNow, "代理担当者と有効な不在期間を指定してください。");
            await ops.Set("preferences:" + Operations.User(c), input); await db.SaveChangesAsync(); return Results.NoContent();
        });
        api.MapGet("/groups", async (AppDb db, Operations ops, HttpContext c) => {
            var result = new List<object>(); foreach (var g in await db.Teams.ToListAsync()) { var rules = await ops.Rules(g.Id); result.Add(new { g.Id, g.Name, g.MemberIds, rules.ManagerIds, rules.ForbidSelfApproval, CanManage = await ops.Manages(g.Id, c), Expected = Json.Write(new { g.Name, g.MemberIds, rules }) }); } return result;
        });
        api.MapPut("/groups/{id}", async (string id, GroupManageInput input, AppDb db, Operations ops, HttpContext c) => {
            Engine.Require(await ops.Manages(id, c), "グループ管理権限がありません。", 403);
            Engine.Require(input.Name.Length is > 0 and <= 100 && input.MemberIds.Count <= 1000 && input.ManagerIds.All(input.MemberIds.Contains), "名前・所属・管理者を確認してください。");
            foreach (var member in input.MemberIds) Engine.Require(await ops.Active(member), "無効なメンバーを追加できません。");
            var g = await db.Teams.FindAsync(id); var rules = await ops.Rules(id);
            if (g != null) Engine.Require(input.Expected == Json.Write(new { g.Name, g.MemberIds, rules }), "グループが変更されました。再読み込みしてください。", 409);
            if (!c.User.IsInRole("Admin")) Engine.Require(input.ManagerIds.Order().SequenceEqual(rules.ManagerIds.Order()), "管理者の任命はシステム管理者が行います。", 403);
            if (g == null) { g = new() { Id = id }; db.Teams.Add(g); }
            g.Name = input.Name; g.MemberIds = input.MemberIds.Distinct().ToList();
            await ops.Set("group:" + id, new GroupRules(input.ManagerIds.Distinct().ToList(), input.ForbidSelfApproval)); await db.SaveChangesAsync(); return Results.NoContent();
        });
        api.MapPut("/templates/{id}", async (string id, TemplateEditInput input, AppDb db, Operations ops, HttpContext c) => {
            var t = await db.Templates.FindAsync(id) ?? throw new DomainError("テンプレートがありません。", 404);
            Engine.Require(await ops.CanEditTemplate(t, c), "編集権限がありません。", 403);
            Engine.Require(t.Version == input.Version, "テンプレートが変更されました。", 409);
            Engine.Require(input.Name.Length is > 0 and <= 100, "名前を入力してください。"); Engine.ValidateRoute(input.Route); await ops.ValidateAudience(input.Audience, c);
            if (!(await ops.Get<List<TemplateRevision>>("template:" + id, [])).Any()) await ops.SaveTemplateRevision(t, t.OwnerId, false);
            t.Name = input.Name; t.Audience = input.Audience; t.Route = input.Route; t.Version++;
            await ops.SaveTemplateRevision(t, Operations.User(c), input.ForbidSelfApproval); await db.SaveChangesAsync(); return await ops.TemplateView(t, c);
        });
        api.MapGet("/templates/{id}/versions", async (string id, AppDb db, Operations ops, HttpContext c) => {
            var t = await db.Templates.FindAsync(id) ?? throw new DomainError("テンプレートがありません。", 404);
            Engine.Require(t.OwnerId == Operations.User(c) || Policy.Visible(t.Audience, Operations.User(c), await db.Teams.ToListAsync()) || await ops.CanEditTemplate(t, c), "閲覧権限がありません。", 403);
            return await ops.Get<List<TemplateRevision>>("template:" + id, []);
        });
        api.MapPost("/flows/{id}/duplicate", async (string id, AppDb db, Operations ops, HttpContext c) => {
            var original = await ops.Read(id, c); var d = original.Data(); var contents = new List<ContentItem>();
            foreach (var content in d.Contents) {
                var copy = content with { Id = Guid.NewGuid().ToString("N") };
                if (content.FileId != null) { var source = await db.Files.FindAsync(content.FileId) ?? throw new DomainError("添付がありません。", 404); var file = new StoredFile { OwnerId = Operations.User(c), Name = source.Name, ContentType = source.ContentType, Bytes = source.Bytes, Sha256 = source.Sha256 }; db.Files.Add(file); await ops.Set("file:" + file.Id, new FileState(DateTimeOffset.UtcNow)); copy = copy with { FileId = file.Id }; }
                contents.Add(copy);
            }
            var groups = await db.Teams.ToListAsync();
            var f = new Flow { OwnerId = Operations.User(c), Payload = Json.Write(new FlowData { Title = d.Title[..Math.Min(d.Title.Length, 194)] + "（複製）", Contents = contents, Route = d.Route, GroupIds = d.GroupIds.Where(id => groups.Any(g => g.Id == id && g.MemberIds.Contains(Operations.User(c)))).ToList(), ForbidSelfApproval = d.ForbidSelfApproval, TemplateId = d.TemplateId, TemplateVersion = d.TemplateVersion }) };
            db.Flows.Add(f); await db.SaveChangesAsync(); return Operations.View(f);
        });
        api.MapPost("/flows/{id}/comments", async (string id, CommentInput input, AppDb db, Operations ops, HttpContext c) => {
            var f = await ops.Read(id, c); Operations.Version(f, input.Version); var d = f.Data();
            Engine.Require(!string.IsNullOrWhiteSpace(input.Text) && input.Text.Length <= 4000 && (input.ContentId == null || d.Contents.Any(x => x.Id == input.ContentId)), "コメント本文・添付先を確認してください。");
            d.Comments.Add(new(Guid.NewGuid().ToString("N"), Operations.User(c), input.Text, input.ContentId, DateTimeOffset.UtcNow)); Operations.Touch(f, d);
            await ops.Notify(d.Participants.Append(f.OwnerId).Where(x => x != Operations.User(c)), f, "新しいコメントがあります。"); await db.SaveChangesAsync(); return Operations.View(f);
        });
        api.MapPost("/flows/{id}/remind", async (string id, VersionInput input, AppDb db, Operations ops, HttpContext c) => {
            var f = await ops.Read(id, c); Operations.Version(f, input.Version); var d = f.Data();
            var manager = false; foreach (var g in d.GroupIds) manager |= await ops.Manages(g, c);
            Engine.Require(f.OwnerId == Operations.User(c) || manager, "催促権限がありません。", 403);
            Engine.Require(d.Status == "Pending", "処理中の申請だけ催促できます。", 409);
            Engine.Require(!d.History.Any(h => h.Action == "Remind" && h.At > DateTimeOffset.UtcNow.AddHours(-1)), "催促は1時間に1回までです。", 429);
            d.History.Add(new(Operations.User(c), "Remind", "担当者に確認を依頼", d.Revision, DateTimeOffset.UtcNow)); Operations.Touch(f, d);
            await ops.Notify(Operations.Waiting(d), f, "申請者・管理者から確認の依頼があります。"); await db.SaveChangesAsync(); return Operations.View(f);
        });
        api.MapPost("/flows/{id}/reassign", async (string id, ReassignInput input, AppDb db, Operations ops, HttpContext c) => {
            var f = await ops.Read(id, c); Operations.Version(f, input.Version); var d = f.Data();
            var manager = c.User.IsInRole("Admin"); foreach (var group in d.GroupIds) manager |= await ops.Manages(group, c);
            Engine.Require(manager || input.FromId == Operations.User(c) || f.OwnerId == Operations.User(c) && !await ops.Active(input.FromId), "担当変更権限がありません。", 403);
            Engine.Require(await ops.Active(input.ToId), "変更先のユーザーが無効です。");
            Operations.Reassign(f, d, input.FromId, input.ToId, Operations.User(c), input.Reason); Operations.Touch(f, d);
            await ops.Notify(new[] { input.FromId, input.ToId, f.OwnerId }, f, "担当者が変更されました：" + input.Reason); await db.SaveChangesAsync(); return Operations.View(f);
        });
        api.MapDelete("/flows/{id}", async (string id, int version, AppDb db, Operations ops, HttpContext c) => {
            var f = await ops.Read(id, c); Operations.Version(f, version); var d = f.Data();
            Engine.Require(f.OwnerId == Operations.User(c) && d.Status is "Draft" or "Returned" or "Recalled", "申請者が編集可能な申請だけ削除できます。", 403);
            d.DeletedAt = DateTimeOffset.UtcNow; d.History.Add(new(Operations.User(c), "Delete", "ごみ箱へ移動", d.Revision, DateTimeOffset.UtcNow)); Operations.Touch(f, d); await db.SaveChangesAsync(); return Results.NoContent();
        });
        api.MapPost("/flows/{id}/restore", async (string id, VersionInput input, AppDb db, Operations ops, HttpContext c) => {
            var f = await ops.Read(id, c, true); Operations.Version(f, input.Version); var d = f.Data();
            Engine.Require(f.OwnerId == Operations.User(c) && d.DeletedAt != null && d.DeletedAt > DateTimeOffset.UtcNow.AddDays(-30), "この申請は復元できません。", 403);
            d.DeletedAt = null; d.History.Add(new(Operations.User(c), "Restore", "ごみ箱から復元", d.Revision, DateTimeOffset.UtcNow)); Operations.Touch(f, d); await db.SaveChangesAsync(); return Operations.View(f);
        });
        api.MapGet("/files-trash", async (AppDb db, Operations ops, HttpContext c) => {
            var result = new List<object>(); foreach (var file in await db.Files.Where(f => f.OwnerId == Operations.User(c)).Select(f => new { f.Id, f.Name }).ToListAsync()) { var state = await ops.Get<FileState?>("file:" + file.Id, null); if (state?.DeletedAt != null) result.Add(new { file.Id, file.Name, state.DeletedAt }); } return result;
        });
        api.MapPost("/files/{id}/restore", async (string id, AppDb db, Operations ops, HttpContext c) => {
            var file = await db.Files.FindAsync(id) ?? throw new DomainError("ファイルがありません。", 404); var state = await ops.Get<FileState?>("file:" + id, null);
            Engine.Require(file.OwnerId == Operations.User(c) && state?.DeletedAt > DateTimeOffset.UtcNow.AddDays(-30), "復元できません。", 403);
            await ops.Set("file:" + id, state! with { DeletedAt = null, CreatedAt = DateTimeOffset.UtcNow }); await db.SaveChangesAsync(); return Results.NoContent();
        });
        api.MapPut("/admin/accounts/{id}", async (string id, AccountInput input, AppDb db, Operations ops) => {
            Engine.Require(id != "admin" && await db.People.AnyAsync(p => p.Id == id), "このアカウントは変更できません。");
            var state = await ops.Account(id);
            Engine.Require(state.DeletedAt == null, "削除済みのユーザーは変更できません。", 410);
            await ops.Set("account:" + id, state with { Disabled = input.Disabled, Stamp = state.Stamp + 1 });
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization("Admin");
        api.MapGet("/admin/accounts", async (AppDb db, Operations ops) => { var result = new List<object>(); foreach (var p in await db.People.ToListAsync()) result.Add(new { p.Id, State = await ops.Account(p.Id) }); return result; }).RequireAuthorization("Admin");
        api.MapGet("/flows/{id}/export", async (string id, AppDb db, Operations ops, HttpContext c) => {
            var f = await ops.Read(id, c); using var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true)) {
                await Write(zip, "request.json", Json.Write(Operations.View(f)));
                var names = (await db.People.ToListAsync()).ToDictionary(p => p.Id, p => p.Name);
                await Write(zip, "summary.md", $"# {f.Data().Title}\n\n申請者: {names.GetValueOrDefault(f.OwnerId, f.OwnerId)}\n状態: {f.Data().Status}\n\n" + string.Join("\n", f.Data().History.Select(h => $"- {h.At:O} {names.GetValueOrDefault(h.ActorId, h.ActorId)} {h.Action}: {h.Comment}")));
                foreach (var content in f.Data().Contents.Where(x => x.Kind == "Markdown")) await Write(zip, "documents/" + Guid.NewGuid().ToString("N") + ".md", "# " + content.Name + "\n\n" + content.Markdown);
                foreach (var fileId in Operations.FileIds(f.Data())) if (await db.Files.FindAsync(fileId) is { } file) { var entry = zip.CreateEntry("attachments/" + file.Id + ".pdf"); await using var stream = entry.Open(); await stream.WriteAsync(file.Bytes); }
            }
            return Results.File(output.ToArray(), "application/zip", "request-" + f.Id + ".zip");
        });
        api.MapGet("/admin/backup", async (AppDb db, IConfiguration config, IWebHostEnvironment env) => {
            var root = Path.GetFullPath(config["DataDirectory"] ?? Path.Combine(env.ContentRootPath, "data"));
            using var output = new MemoryStream(); using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true)) {
                var snapshot = Path.Combine(root, "snapshot-" + Guid.NewGuid().ToString("N") + ".db");
                try { await using var source = new SqliteConnection(db.Database.GetConnectionString()); await source.OpenAsync(); await using (var destination = new SqliteConnection("Data Source=" + snapshot + ";Pooling=False")) { await destination.OpenAsync(); source.BackupDatabase(destination); } zip.CreateEntryFromFile(snapshot, "workflow.db"); }
                finally { if (File.Exists(snapshot)) File.Delete(snapshot); }
                if (Directory.Exists(Path.Combine(root, "keys"))) foreach (var file in Directory.GetFiles(Path.Combine(root, "keys"), "*.xml")) zip.CreateEntryFromFile(file, "keys/" + Path.GetFileName(file));
                await Write(zip, "manifest.json", Json.Write(new { format = 1, createdAt = DateTimeOffset.UtcNow, database = "workflow.db", keys = "keys", windowsDpapi = OperatingSystem.IsWindows() }));
            }
            return Results.File(output.ToArray(), "application/zip", "ts-workflow-backup-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + ".zip");
        }).RequireAuthorization("Admin");
        api.MapPost("/admin/maintenance", async (OperationsMaintenance maintenance, CancellationToken ct) => { await maintenance.Run(ct); return Results.NoContent(); }).RequireAuthorization("Admin");
    }
    private static async Task Write(ZipArchive zip, string name, string text) { await using var stream = zip.CreateEntry(name).Open(); await stream.WriteAsync(Encoding.UTF8.GetBytes(text)); }
}

public sealed class OperationsMaintenance(AppDb db, Operations ops)
{
    public async Task Run(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow; var flows = await db.Flows.ToListAsync(ct);
        foreach (var flow in flows) {
            var d = flow.Data();
            if (d.DeletedAt < now.AddDays(-30)) { db.Flows.Remove(flow); continue; }
            if (d.DeletedAt == null && d.Status == "Pending" && d.DueAt < now) await ops.Notify(Operations.Waiting(d).Append(flow.OwnerId), flow, "対応期限を超過しています。", $"overdue:{flow.Id}:{d.Revision}:{d.CurrentStage}:{now:yyyyMMdd}");
        }
        var retained = flows.Where(f => !db.Entry(f).State.Equals(EntityState.Deleted)).SelectMany(f => Operations.FileIds(f.Data())).ToHashSet();
        foreach (var file in await db.Files.Select(f => new { f.Id }).ToListAsync(ct)) {
            var state = await ops.Get("file:" + file.Id, new FileState(now));
            if (retained.Contains(file.Id)) continue;
            if (state.DeletedAt < now.AddDays(-30)) { await db.Files.Where(f => f.Id == file.Id).ExecuteDeleteAsync(ct); var row = await db.Settings.FindAsync(["file:" + file.Id], ct); if (row != null) db.Settings.Remove(row); }
            else if (state.DeletedAt == null && state.CreatedAt < now.AddDays(-1)) await ops.Set("file:" + file.Id, state with { DeletedAt = now });
            else if (await db.Settings.FindAsync(["file:" + file.Id], ct) == null) await ops.Set("file:" + file.Id, state);
        }
        foreach (var row in await db.Settings.Where(s => s.Id.StartsWith("notice:")).ToListAsync(ct)) if (Json.Read<Notice>(row.Payload).At < now.AddDays(-90)) db.Settings.Remove(row);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
public sealed class OperationsWorker(IServiceScopeFactory scopes, ILogger<OperationsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try { while (await timer.WaitForNextTickAsync(token)) { try { using var scope = scopes.CreateScope(); await scope.ServiceProvider.GetRequiredService<OperationsMaintenance>().Run(token); } catch (OperationCanceledException) when (token.IsCancellationRequested) { break; } catch (Exception e) { logger.LogError(e, "Workflow maintenance failed"); } } }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
