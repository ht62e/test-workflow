using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Workflow;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)!;
}
public sealed class Person
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Login { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsAdmin { get; set; }
    [JsonIgnore] public string? PasswordHash { get; set; }
    public string AuthenticationSource => IsAdmin ? "BuiltIn" : PasswordHash != null ? "Local" : "Ldap";
}
public sealed class Team
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public List<string> MemberIds { get; set; } = [];
}
// Reusable audience policy; resource types compose it rather than reimplementing group checks.
public sealed record Audience(string Kind, List<string> GroupIds);
public sealed record Target(string Kind, string Id);
public sealed record Stage(string Id, string Name, string Kind, string Rule, List<Target> Targets);
public sealed record ContentItem(string Id, string Kind, string Name, string? Markdown, string? FileId);
public sealed record Decision(string UserId, string Action, string Comment, DateTimeOffset At);
public sealed record Event(string ActorId, string Action, string Comment, int Revision, DateTimeOffset At, string? StageName = null);
public sealed record Submission(int Revision, string Title, List<ContentItem> Contents, List<StageRun> Runs, List<string>? GroupIds = null, DateTimeOffset? DueAt = null, bool ForbidSelfApproval = false, string? TemplateId = null, int? TemplateVersion = null);
public sealed record Discussion(string Id, string AuthorId, string Text, string? ContentId, DateTimeOffset At);
public sealed class StageRun
{
    public Stage Definition { get; set; } = new("", "", "Review", "All", []);
    public List<string> Assignees { get; set; } = [];
    public List<Decision> Decisions { get; set; } = [];
}
public sealed class FlowData
{
    public string Title { get; set; } = "";
    public List<ContentItem> Contents { get; set; } = [];
    public List<Stage> Route { get; set; } = [];
    public List<StageRun> Runs { get; set; } = [];
    public List<Event> History { get; set; } = [];
    public List<Submission> Submissions { get; set; } = [];
    public List<Discussion> Comments { get; set; } = [];
    public List<string> GroupIds { get; set; } = [];
    public List<string> Participants { get; set; } = [];
    public DateTimeOffset? DueAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public bool ForbidSelfApproval { get; set; }
    public string? TemplateId { get; set; }
    public int? TemplateVersion { get; set; }
    public string Status { get; set; } = "Draft";
    public int CurrentStage { get; set; }
    public int Revision { get; set; }
}
public sealed class Flow
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OwnerId { get; set; } = "";
    public int Version { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Payload { get; set; } = Json.Write(new FlowData());
    public FlowData Data() => Json.Read<FlowData>(Payload);
}
public sealed class RouteTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public int Version { get; set; } = 1;
    public Audience Audience { get; set; } = new("Global", []);
    public List<Stage> Route { get; set; } = [];
}
public sealed class StoredFile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OwnerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ContentType { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
    public string Sha256 { get; set; } = "";
}
public sealed class Setting
{
    public string Id { get; set; } = "ldap";
    public string Payload { get; set; } = "";
}
public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Person> People => Set<Person>();
    public DbSet<Team> Teams => Set<Team>();
    public DbSet<Flow> Flows => Set<Flow>();
    public DbSet<RouteTemplate> Templates => Set<RouteTemplate>();
    public DbSet<StoredFile> Files => Set<StoredFile>();
    public DbSet<Setting> Settings => Set<Setting>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Person>().HasIndex(p => p.Login).IsUnique();
        b.Entity<Person>().Property(p => p.Login).IsConcurrencyToken();
        b.Entity<Person>().Property(p => p.Name).IsConcurrencyToken();
        b.Entity<Person>().Property(p => p.PasswordHash).IsConcurrencyToken();
        b.Entity<Flow>().Property(f => f.Version).IsConcurrencyToken();
        b.Entity<RouteTemplate>().Property(t => t.Version).IsConcurrencyToken();
        b.Entity<Setting>().Property(s => s.Payload).IsConcurrencyToken();
        b.Entity<Team>().Property(t => t.Name).IsConcurrencyToken();
        b.Entity<Team>().Property(t => t.MemberIds).IsConcurrencyToken().HasConversion(v => Json.Write(v), v => Json.Read<List<string>>(v))
            .Metadata.SetValueComparer(new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<string>>((a, c) => a!.SequenceEqual(c!), v => v.Aggregate(0, (h, s) => HashCode.Combine(h, s.GetHashCode())), v => v.ToList()));
        b.Entity<RouteTemplate>().Property(t => t.Route).HasConversion(v => Json.Write(v), v => Json.Read<List<Stage>>(v))
            .Metadata.SetValueComparer(new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<Stage>>((a, c) => Json.Write(a) == Json.Write(c), v => Json.Write(v).GetHashCode(), v => Json.Read<List<Stage>>(Json.Write(v))));
        b.Entity<RouteTemplate>().Property(t => t.Audience).HasConversion(v => Json.Write(v), v => Json.Read<Audience>(v));
    }
}
public sealed class DomainError(string message, int status = 400) : Exception(message) { public int Status { get; } = status; }
public static class Policy
{
    public static bool Visible(Audience a, string userId, IEnumerable<Team> teams) => a.Kind == "Global" || teams.Any(t => a.GroupIds.Contains(t.Id) && t.MemberIds.Contains(userId));
    public static bool CanRead(Flow f, string userId) => f.OwnerId == userId || f.Data().Participants.Contains(userId) || f.Data().Runs.Any(r => r.Assignees.Contains(userId));
}
public static class Engine
{
    public static void Require(bool condition, string message, int status = 400) { if (!condition) throw new DomainError(message, status); }
    public static void ValidateRoute(List<Stage> route)
    {
        Require(route.Count is > 0 and <= 30, "ルートは1〜30ステップで指定してください。");
        Require(route.Select(s => s.Id).Distinct().Count() == route.Count, "ステップIDが重複しています。");
        foreach (var s in route)
        {
            Require(!string.IsNullOrWhiteSpace(s.Id) && !string.IsNullOrWhiteSpace(s.Name) && s.Name.Length <= 100, "ステップ名が必要です。");
            Require(s.Kind is "Review" or "Approve" or "Circulate", "ステップ種別が不正です。");
            Require(s.Rule is "All" or "Any", "AND / OR条件が不正です。");
            Require(s.Targets.Count is > 0 and <= 100 && s.Targets.All(t => t.Kind is "User" or "Group"), "担当者を指定してください。");
        }
    }
    public static void Submit(Flow f, FlowData d, string actor, List<Person> people, List<Team> teams)
    {
        Require(d.DeletedAt == null, "削除された申請です。", 409);
        Require(f.OwnerId == actor, "申請者のみ実行できます。", 403);
        Require(d.Status is "Draft" or "Returned" or "Recalled", "この状態では申請できません。", 409);
        Require(!string.IsNullOrWhiteSpace(d.Title) && d.Title.Length <= 200 && d.Contents.Count > 0, "タイトルと添付が必要です。");
        Require(d.Contents.All(c => !string.IsNullOrWhiteSpace(c.Id) && !string.IsNullOrWhiteSpace(c.Name) && (c.Kind != "Markdown" || !string.IsNullOrWhiteSpace(c.Markdown))), "添付名とMarkdown本文を入力してください。");
        ValidateRoute(d.Route);
        var runs = d.Route.Select(s => new StageRun {
            Definition = s,
            Assignees = s.Targets.SelectMany(t => t.Kind == "User"
                ? people.Where(p => p.Id == t.Id).Select(p => p.Id)
                : teams.Where(g => g.Id == t.Id).SelectMany(g => g.MemberIds)).Distinct().ToList()
        }).ToList();
        Require(d.Route.SelectMany(s => s.Targets).All(t => t.Kind == "User" ? people.Any(p => p.Id == t.Id) : teams.Any(g => g.Id == t.Id)), "存在しない担当者・グループがあります。");
        Require(runs.All(r => r.Assignees.Count > 0), "メンバーがいないステップがあります。");
        Require(!d.ForbidSelfApproval || runs.All(r => r.Definition.Kind == "Circulate" || !r.Assignees.Contains(f.OwnerId)), "自己照査・自己承認は禁止されています。");
        Require(d.DueAt == null || d.DueAt > DateTimeOffset.UtcNow, "期限は未来の日時を指定してください。");
        d.Runs = runs; d.CurrentStage = 0; d.Revision++; d.Status = "Pending";
        d.Participants = d.Participants.Concat(runs.SelectMany(r => r.Assignees)).Distinct().ToList();
        d.Submissions.Add(Json.Read<Submission>(Json.Write(new Submission(d.Revision, d.Title, d.Contents, runs, d.GroupIds, d.DueAt, d.ForbidSelfApproval, d.TemplateId, d.TemplateVersion))));
        d.History.Add(new(actor, "Submit", "申請", d.Revision, DateTimeOffset.UtcNow));
    }
    public static void Act(Flow f, FlowData d, string actor, string action, string comment)
    {
        Require(d.DeletedAt == null, "削除された申請です。", 409);
        Require(d.Status == "Pending", "すでに処理済み、または申請中ではありません。", 409);
        Require(comment.Length <= 2000, "コメントは2000文字以内です。");
        var stageName = d.Runs[d.CurrentStage].Definition.Name;
        if (action == "Recall")
        {
            Require(f.OwnerId == actor, "申請者のみ引き戻せます。", 403); d.Status = "Recalled";
        }
        else
        {
            var run = d.Runs[d.CurrentStage];
            Require(run.Assignees.Contains(actor), "このステップの担当者ではありません。", 403);
            Require(!d.ForbidSelfApproval || actor != f.OwnerId || run.Definition.Kind == "Circulate", "自己照査・自己承認は禁止されています。", 403);
            Require(!run.Decisions.Any(a => a.UserId == actor), "すでに回答済みです。", 409);
            Require(action is "Accept" or "Return" or "Reject", "アクションが不正です。");
            Require(run.Definition.Kind != "Circulate" || action == "Accept", "回覧では確認のみ実行できます。");
            Require(action == "Accept" || !string.IsNullOrWhiteSpace(comment), "理由を入力してください。");
            run.Decisions.Add(new(actor, action, comment, DateTimeOffset.UtcNow));
            if (action == "Return") d.Status = "Returned";
            else if (action == "Reject") d.Status = "Rejected";
            else if (run.Definition.Rule == "Any" || run.Assignees.All(id => run.Decisions.Any(x => x.UserId == id && x.Action == "Accept")))
            {
                d.CurrentStage++;
                if (d.CurrentStage == d.Runs.Count) d.Status = "Completed";
            }
        }
        d.History.Add(new(actor, action, comment, d.Revision, DateTimeOffset.UtcNow, stageName));
    }
}
