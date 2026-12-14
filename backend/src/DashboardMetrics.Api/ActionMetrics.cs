using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DashboardMetrics.Domain.Projects;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

internal static class ActionMetrics
{
    public const string AuthenticationScheme = "GitHubActions";
    public const string Audience = "quality-hub-metrics";
    private const int MaxPayloadBytes = 4 * 1024 * 1024;
    private static readonly Regex RepoPattern = new(@"^Conecta-ag/test-(api|ui)-conecta-([a-z0-9-]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static void MapEndpoints(WebApplication app, RouteGroupBuilder api)
    {
        app.MapPost("/api/v1/ci/metrics", Ingest)
            .RequireAuthorization(AuthenticationScheme)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxPayloadBytes));
        api.MapGet("/projects/{projectId}/ci-metrics", Read);
    }

    private static async Task<IResult> Ingest(JsonElement input, ClaimsPrincipal caller, IProjectRepository projects, IMongoDatabase db, CancellationToken ct)
    {
        var repository = caller.FindFirstValue("repository") ?? "";
        var match = RepoPattern.Match(repository);
        if (!match.Success) return Results.StatusCode(403);
        var layer = match.Groups[1].Value.ToLowerInvariant();
        var slug = match.Groups[2].Value.ToLowerInvariant();
        var workflow = $"{repository}/.github/workflows/ci-{layer}-test-{slug}.yml@refs/heads/main";
        // Rodada agendada da main: agendamento do GitHub (schedule) ou disparo do Jenkins (workflow_dispatch).
        var eventName = caller.FindFirstValue("event_name") ?? "";
        if (eventName is not ("schedule" or "workflow_dispatch") || caller.FindFirstValue("ref") != "refs/heads/main" ||
            caller.FindFirstValue("workflow_ref") != workflow) return Results.StatusCode(403);

        var runId = caller.FindFirstValue("run_id");
        var attempt = caller.FindFirstValue("run_attempt");
        if (!ulong.TryParse(runId, out _) || !int.TryParse(attempt, out var runAttempt) || runAttempt < 1) return Results.StatusCode(403);
        if (!ValidReport(input, repository, layer, eventName, runId!, runAttempt, out var generatedAt)) return Results.BadRequest(new { message = "Relatório inválido para esta execução." });
        var raw = input.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > MaxPayloadBytes) return Results.StatusCode(413);
        var project = (await projects.ListAsync(ct)).Any(p => Repositories(p).Contains(repository.ToLowerInvariant()));
        if (!project) return Results.StatusCode(403);

        var key = $"{repository.ToLowerInvariant()}:{runId}:{runAttempt}";
        var record = new BsonDocument
        {
            { "_id", key },
            { "repository", repository.ToLowerInvariant() },
            { "generatedAt", generatedAt.UtcDateTime },
            { "report", BsonDocument.Parse(raw) },
        };
        var runs = Runs(db);
        await runs.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("repository").Descending("generatedAt")), cancellationToken: ct);
        await runs.ReplaceOneAsync(Builders<BsonDocument>.Filter.Eq("_id", key), record, new ReplaceOptions { IsUpsert = true }, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Read(string projectId, IProjectRepository projects, IMongoDatabase db, CancellationToken ct)
    {
        var project = await projects.GetByIdAsync(projectId, ct);
        if (project is null) return Results.NotFound();
        var repositories = Repositories(project).ToArray();
        if (repositories.Length == 0) return Results.Ok(Array.Empty<object>());
        var filter = Builders<BsonDocument>.Filter.In("repository", repositories);
        var reports = await Runs(db).Find(filter)
            .Sort(Builders<BsonDocument>.Sort.Descending("generatedAt"))
            .Limit(500)
            .Project(Builders<BsonDocument>.Projection.Include("report").Exclude("_id"))
            .ToListAsync(ct);
        var json = new BsonArray(reports.Select(r => r["report"])).ToJson(new JsonWriterSettings { OutputMode = JsonOutputMode.RelaxedExtendedJson });
        return Results.Content(json, "application/json");
    }

    private static IMongoCollection<BsonDocument> Runs(IMongoDatabase db) => db.GetCollection<BsonDocument>("ci_metric_runs");

    private static IEnumerable<string> Repositories(Project project)
    {
        if (ProjectFronts.HasApi(project.Fronts) && project.ApiRepoOwner is not null && project.ApiRepoName is not null)
            yield return $"{project.ApiRepoOwner}/{project.ApiRepoName}".ToLowerInvariant();
        if (ProjectFronts.HasUi(project.Fronts) && project.UiRepoOwner is not null && project.UiRepoName is not null)
            yield return $"{project.UiRepoOwner}/{project.UiRepoName}".ToLowerInvariant();
    }

    private static bool ValidReport(JsonElement input, string repository, string layer, string eventName, string runId, int attempt, out DateTimeOffset date)
    {
        date = default;
        return input.ValueKind == JsonValueKind.Object &&
            Text(input, "repository") == repository &&
            (string.Equals(Text(input, "testLayer"), layer, StringComparison.OrdinalIgnoreCase) ||
                layer == "ui" && Text(input, "testLayer") == "UI/E2E") &&
            input.TryGetProperty("schemaVersion", out var schema) && schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var version) && version == 1 &&
            DateTimeOffset.TryParse(Text(input, "generatedAt"), out date) && date <= DateTimeOffset.UtcNow.AddMinutes(5) &&
            input.TryGetProperty("run", out var run) && run.ValueKind == JsonValueKind.Object &&
            Text(run, "id") == runId && Text(run, "branch") == "main" && Text(run, "event") == eventName &&
            run.TryGetProperty("attempt", out var runAttempt) && runAttempt.ValueKind == JsonValueKind.Number && runAttempt.TryGetInt32(out var value) && value == attempt &&
            input.TryGetProperty("tests", out var tests) && tests.ValueKind == JsonValueKind.Object &&
            new[] { "total", "passed", "failed", "flaky", "errors", "skipped", "pending" }.All(key =>
                tests.TryGetProperty(key, out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n is >= 0 and <= 10000) &&
            input.TryGetProperty("testResults", out var results) && results.ValueKind == JsonValueKind.Array &&
            results.GetArrayLength() <= 10000 && results.EnumerateArray().All(test => test.ValueKind == JsonValueKind.Object &&
                !string.IsNullOrWhiteSpace(Text(test, "title")) && !string.IsNullOrWhiteSpace(Text(test, "testKey")) &&
                Text(test, "status") is "passed" or "failed" or "flaky" or "skipped" or "pending" or "interrupted");
    }

    private static string? Text(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
