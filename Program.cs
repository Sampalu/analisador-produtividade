using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Data.Sqlite;

// === Entities ===
public record CommitAuthor(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("date")] DateTime Date);

public record CommitStats(
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("additions")] int Additions,
    [property: JsonPropertyName("deletions")] int Deletions);

public record CommitFile(
    [property: JsonPropertyName("filename")] string Filename,
    [property: JsonPropertyName("additions")] int Additions,
    [property: JsonPropertyName("deletions")] int Deletions,
    [property: JsonPropertyName("changes")] int Changes,
    [property: JsonPropertyName("patch")] string? Patch);

public record CommitDetails(
    [property: JsonPropertyName("sha")] string Sha,
    [property: JsonPropertyName("stats")] CommitStats Stats,
    [property: JsonPropertyName("files")] List<CommitFile> Files);

public record CommitInfo(
    [property: JsonPropertyName("author")] CommitAuthor Author);

public record GitHubUser(
    [property: JsonPropertyName("login")] string Login);

public record CommitResponse(
    [property: JsonPropertyName("sha")] string Sha,
    [property: JsonPropertyName("commit")] CommitInfo Commit,
    [property: JsonPropertyName("author")] GitHubUser? GitHubUser);

public record CommitSummary(
    string Sha,
    string Author,
    DateTime Date,
    CommitDetails? Details);

public record GitHubRepo
{
    [property: JsonPropertyName("full_name")]
    public string? FullName { get; set; }

    [property: JsonPropertyName("description")]
    public string? Description { get; set; }

    [property: JsonPropertyName("topics")]
    public List<string>? Topics { get; set; }

    [property: JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    public string Equipe { get; set; } = string.Empty;
}

// === ExternalService ===
public sealed class GitHubClientExternalService
{
    private static readonly Lazy<GitHubClientExternalService> lazyInstance =
        new(() => new GitHubClientExternalService());

    private readonly string Token = "SEU_TOKEN_AQUI";

    public static GitHubClientExternalService Instance => lazyInstance.Value;
    public HttpClient Client { get; }
    public string Owner => "organizacao-corp";

    private GitHubClientExternalService()
    {
        Client = new HttpClient
        {
            BaseAddress = new Uri("https://api.github.com/")
        };
        Client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token);
        Client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("DotNetApp", "1.0"));
        Client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github.mercy-preview+json"));
    }
}

// === Repositories ===
public abstract class Repository
{
    private readonly string _dbPath = "commits.db";

    protected string ConnectionString { get; }

    public Repository()
    {
        ConnectionString = $"Data Source={_dbPath}";
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Execute(
            $"{CreateGitHubRepo} {CreateCommitFile} {CreateCommitSummary} {CreateCommitClassification} {CreateCommitByAuthorEquipe} {CreateCommitByEquipeRepository}");
    }

    private string CreateCommitByEquipeRepository =>
        @"DROP VIEW IF EXISTS CommitByEquipeRepository;
CREATE VIEW CommitByEquipeRepository AS 
SELECT 
    gr.Equipe,
    cs.GitHubRepoName AS Repository,
    MIN(datetime(cs.CreatedAt)) AS FirstCommitAt,
    MAX(datetime(cs.CreatedAt)) AS LastCommitAt,
    COUNT(DISTINCT cs.Sha) AS TotalCommits,
    (SELECT COUNT(*) FROM CommitFile cf WHERE cf.Sha IN (SELECT Sha FROM CommitSummary WHERE GitHubRepoName=cs.GitHubRepoName)) AS TotalFilesAffected,
    SUM(cs.StatsAdditions) AS TotalAdditions,
    SUM(cs.StatsDeletions) AS TotalDeletions,
    SUM(cs.StatsTotal) AS TotalChanges,
    ROUND(SUM(cs.StatsAdditions+(cs.StatsDeletions*0.75)),2) AS TotalEffortScore 
FROM CommitSummary cs 
LEFT JOIN GitHubRepo gr ON gr.Name=cs.GitHubRepoName 
GROUP BY cs.GitHubRepoName 
UNION ALL 
SELECT 
    gr.Equipe,
    '' AS Repository,
    MIN(datetime(cs.CreatedAt)) AS FirstCommitAt,
    MAX(datetime(cs.CreatedAt)) AS LastCommitAt,
    COUNT(DISTINCT cs.Sha) AS TotalCommits,
    (SELECT COUNT(*) FROM CommitFile cf WHERE cf.Sha IN (SELECT Sha FROM CommitSummary WHERE GitHubRepoName IN (SELECT Name FROM GitHubRepo WHERE Equipe=gr.Equipe))) AS TotalFilesAffected,
    SUM(cs.StatsAdditions) AS TotalAdditions,
    SUM(cs.StatsDeletions) AS TotalDeletions,
    SUM(cs.StatsTotal) AS TotalChanges,
    ROUND(SUM(cs.StatsAdditions+(cs.StatsDeletions*0.75)),2) AS TotalEffortScore 
FROM CommitSummary cs 
LEFT JOIN GitHubRepo gr ON gr.Name=cs.GitHubRepoName 
GROUP BY gr.Equipe 
ORDER BY Equipe,Repository;";

    private string CreateCommitByAuthorEquipe =>
        @"DROP VIEW IF EXISTS CommitByAuthorEquipe;
CREATE VIEW CommitByAuthorEquipe AS 
WITH EffortBase AS (
    SELECT
        Author,
        Sha,
        Equipe,
        GitHubRepoName,
        EffortScoreByCommit,
        ImpactByCommit,
        EffortScoreByFiles,
        Classification,
        datetime(CreatedAt) AS CreatedAt,
        CASE 
            WHEN datetime(CreatedAt)>=datetime('now','-1 day') THEN 'Last 24h' 
            WHEN datetime(CreatedAt)>=datetime('now','-7 day') THEN 'Last 7 days' 
            WHEN datetime(CreatedAt)>=datetime('now','-1 month') THEN 'Last 30 days' 
            WHEN datetime(CreatedAt)>=datetime('now','-3 month') THEN 'Last 3 months' 
            WHEN datetime(CreatedAt)>=datetime('now','-6 month') THEN 'Last 6 months' 
            ELSE 'All Time' 
        END AS Period 
    FROM CommitClassification
) 
SELECT 
    Period,
    Author,
    Equipe,
    COUNT(*) AS TotalCommits,
    (SELECT COUNT(*) FROM CommitFile cf WHERE cf.Sha IN (SELECT Sha FROM EffortBase eb WHERE eb.Author=e.Author AND eb.Equipe=e.Equipe AND eb.Period=e.Period)) AS TotalFilesAffected,
    SUM(EffortScoreByCommit) AS TotalEffort,
    SUM(ImpactByCommit) AS TotalImpact,
    SUM(EffortScoreByFiles) AS TotalEffortByFiles,
    COUNT(CASE WHEN Classification='Heavy Refactor' THEN 1 END) AS HeavyRefactors,
    COUNT(CASE WHEN Classification='High' THEN 1 END) AS Highs,
    COUNT(CASE WHEN Classification='Medium' THEN 1 END) AS Mediums,
    COUNT(CASE WHEN Classification='Low' THEN 1 END) AS Lows 
FROM EffortBase e 
GROUP BY Period,Author,Equipe 
UNION ALL 
SELECT 
    'All Time' AS Period,
    Author,
    Equipe,
    COUNT(*) AS TotalCommits,
    (SELECT COUNT(*) FROM CommitFile cf WHERE cf.Sha IN (SELECT Sha FROM EffortBase eb WHERE eb.Author=e.Author AND eb.Equipe=e.Equipe)) AS TotalFilesAffected,
    SUM(EffortScoreByCommit),
    SUM(ImpactByCommit),
    SUM(EffortScoreByFiles),
    COUNT(CASE WHEN Classification='Heavy Refactor' THEN 1 END),
    COUNT(CASE WHEN Classification='High' THEN 1 END),
    COUNT(CASE WHEN Classification='Medium' THEN 1 END),
    COUNT(CASE WHEN Classification='Low' THEN 1 END) 
FROM EffortBase e 
GROUP BY Author,Equipe 
ORDER BY Period,TotalEffortByFiles DESC;";

    private string CreateCommitClassification =>
        @"DROP VIEW IF EXISTS CommitClassification;
CREATE VIEW CommitClassification AS 
SELECT 
    cs.Author,
    cs.Sha,
    cs.CreatedAt,
    cs.GitHubRepoName,
    gr.Equipe,
    cs.StatsAdditions,
    cs.StatsDeletions,
    cs.StatsTotal,
    COUNT(cf.Filename) AS FileCount,
    ROUND(cs.StatsAdditions+(cs.StatsDeletions*0.75),2) AS EffortScoreByCommit,
    cs.StatsAdditions-cs.StatsDeletions AS ImpactByCommit,
    ROUND((cs.StatsAdditions+(cs.StatsDeletions*0.75))*(1+(COUNT(cf.Filename)/10.0)),2) AS EffortScoreByFiles,
    CASE 
        WHEN ABS(cs.StatsAdditions-cs.StatsDeletions)<5 AND cs.StatsAdditions+cs.StatsDeletions>=30 THEN 'Heavy Refactor' 
        WHEN cs.StatsAdditions+cs.StatsDeletions<10 THEN 'Low' 
        WHEN cs.StatsAdditions+cs.StatsDeletions<50 THEN 'Medium' 
        ELSE 'High' 
    END AS Classification 
FROM CommitSummary cs 
LEFT JOIN CommitFile cf ON cs.Sha=cf.Sha 
LEFT JOIN GitHubRepo gr ON gr.Name=cs.GitHubRepoName 
GROUP BY cs.Sha,cs.Author,gr.Equipe 
ORDER BY cs.CreatedAt DESC;";

    private string CreateGitHubRepo =>
        @"CREATE TABLE IF NOT EXISTS GitHubRepo(
    Name TEXT PRIMARY KEY,
    Equipe TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS idx_GitHubRepo_Equipe ON GitHubRepo(Equipe);";

    private string CreateCommitFile =>
        @"CREATE TABLE IF NOT EXISTS CommitFile(
    Sha TEXT NOT NULL,
    Filename TEXT NOT NULL,
    Patch TEXT NOT NULL,
    Additions INTEGER NOT NULL,
    Deletions INTEGER NOT NULL,
    Changes INTEGER NOT NULL,
    PRIMARY KEY(Sha,Filename,Patch));";

    private string CreateCommitSummary =>
        @"CREATE TABLE IF NOT EXISTS CommitSummary(
    Sha TEXT PRIMARY KEY,
    GitHubRepoName TEXT NOT NULL,
    Author TEXT NOT NULL,
    StatsTotal INTEGER NOT NULL,
    StatsAdditions INTEGER NOT NULL,
    StatsDeletions INTEGER NOT NULL,
    CreatedAt TEXT NOT NULL,
    CreatedAtYear INTEGER NOT NULL,
    CreatedAtMonth INTEGER NOT NULL,
    CreatedAtDay INTEGER NOT NULL,
    CreatedAtHour INTEGER NOT NULL,
    CreatedAtMinute INTEGER NOT NULL,
    CreatedAtSecond INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS idx_CommitSummary_GitHubRepoName ON CommitSummary(GitHubRepoName);
CREATE INDEX IF NOT EXISTS idx_CommitSummary_CreatedAt ON CommitSummary(CreatedAt);
CREATE INDEX IF NOT EXISTS idx_CommitSummary_CreatedAtYearMonth ON CommitSummary(CreatedAtYear,CreatedAtMonth);
CREATE INDEX IF NOT EXISTS idx_CommitSummary_CreatedAtYearMonthDay ON CommitSummary(CreatedAtYear,CreatedAtMonth,CreatedAtDay);";
}

public class GitHubCommitRepository : Repository
{
    public async Task SaveAsync(string gitHubRepoName, CommitSummary entity)
    {
        using var conn = new SqliteConnection(ConnectionString);
        await conn.ExecuteAsync(
            @"INSERT OR REPLACE INTO CommitSummary(Sha,GitHubRepoName,Author,StatsTotal,StatsAdditions,StatsDeletions,CreatedAt,CreatedAtYear,CreatedAtMonth,CreatedAtDay,CreatedAtHour,CreatedAtMinute,CreatedAtSecond)
            VALUES(@Sha,@GitHubRepoName,@Author,@StatsTotal,@StatsAdditions,@StatsDeletions,@CreatedAt,@CreatedAtYear,@CreatedAtMonth,@CreatedAtDay,@CreatedAtHour,@CreatedAtMinute,@CreatedAtSecond);",
            new
            {
                Sha = entity.Sha,
                GitHubRepoName = gitHubRepoName,
                Author = entity.Author,
                StatsTotal = entity.Details?.Stats.Total ?? 0,
                StatsAdditions = entity.Details?.Stats.Additions ?? 0,
                StatsDeletions = entity.Details?.Stats.Deletions ?? 0,
                CreatedAt = entity.Date.ToString("o", CultureInfo.InvariantCulture),
                CreatedAtYear = entity.Date.Year,
                CreatedAtMonth = entity.Date.Month,
                CreatedAtDay = entity.Date.Day,
                CreatedAtHour = entity.Date.Hour,
                CreatedAtMinute = entity.Date.Minute,
                CreatedAtSecond = entity.Date.Second
            });

        foreach (CommitFile commitFile in entity.Details?.Files ?? Enumerable.Empty<CommitFile>())
        {
            await conn.ExecuteAsync(
                @"INSERT OR REPLACE INTO CommitFile(Sha,Filename,Patch,Additions,Deletions,Changes)
                VALUES(@Sha,@Filename,@Patch,@Additions,@Deletions,@Changes);",
                new
                {
                    Sha = entity.Sha,
                    Filename = commitFile.Filename,
                    Patch = commitFile.Patch ?? string.Empty,
                    Additions = commitFile.Additions,
                    Deletions = commitFile.Deletions,
                    Changes = commitFile.Changes
                });
        }
    }
}

public class GitHubRepoRepository : Repository
{
    public async Task SaveAsync(GitHubRepo entity)
    {
        using var conn = new SqliteConnection(ConnectionString);
        await conn.ExecuteAsync(
            "INSERT OR REPLACE INTO GitHubRepo(Name,Equipe) VALUES(@Name,@Equipe)",
            entity);
    }

    public async Task<List<GitHubRepo>> GetAllAsync()
    {
        using var conn = new SqliteConnection(ConnectionString);
        IEnumerable<GitHubRepo> result = await conn.QueryAsync<GitHubRepo>(
            "SELECT Name,Equipe FROM GitHubRepo ORDER BY Equipe DESC");
        return result.ToList();
    }

    public async Task<List<GitHubRepo>> GetAllPorEquipeAsync(string equipe)
    {
        using var conn = new SqliteConnection(ConnectionString);
        IEnumerable<GitHubRepo> result = await conn.QueryAsync<GitHubRepo>(
            "SELECT Name,Equipe FROM GitHubRepo WHERE Equipe=@Equipe ORDER BY Equipe DESC",
            new { Equipe = equipe });
        return result.ToList();
    }

    public async Task<bool> CommitExistsAsync(string sha)
    {
        using var conn = new SqliteConnection(ConnectionString);
        int result = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM Commits WHERE Sha=@Sha",
            new { Sha = sha });
        return result > 0;
    }
}

// === Services ===
public class CommitsService
{
    public CommitsService(DateTime since, GitHubCommitRepository gitHubCommitRepository)
    {
        Since = since;
        GitHubCommitRepository = gitHubCommitRepository;
    }

    private DateTime Since { get; }
    private GitHubCommitRepository GitHubCommitRepository { get; }

    public async Task<List<CommitSummary>> ObterAsync(string repo)
    {
        string owner = GitHubClientExternalService.Instance.Owner;
        HttpClient client = GitHubClientExternalService.Instance.Client;
        var result = new ConcurrentBag<CommitSummary>();
        var page = 1;
        bool hasMore = true;

        do
        {
            Console.WriteLine("Página " + (page + 1));
            var url = $"repos/{owner}/{repo}/commits?per_page=100&page={page}&since={Since:O}";
            var response = await client.GetAsync(url);

            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"Falha ao buscar página {page}, ignorando. Status: {response.StatusCode}");
                page++;
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    break;
                continue;
            }

            var json = await response.Content.ReadAsStringAsync();
            var commits = JsonSerializer.Deserialize<List<CommitResponse>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (commits is null || commits.Count == 0)
                break;

            int maxDeg = (int)(Environment.ProcessorCount * 0.85);
            await Parallel.ForEachAsync(commits, new ParallelOptions { MaxDegreeOfParallelism = maxDeg },
                async (commit, ct) =>
                {
                    if (commit.Commit?.Author?.Date is not DateTime date)
                        return;

                    CommitDetails? details = await ObterDetalhesDoCommit(repo, commit.Sha);
                    if (details is null)
                    {
                        Console.WriteLine($"Commit {commit.Sha} não retornou detalhes.");
                        return;
                    }

                    var summary = new CommitSummary(
                        commit.Sha,
                        commit.GitHubUser?.Login ?? commit.Commit?.Author?.Name ?? "Desconhecido",
                        date,
                        details);

                    try
                    {
                        await GitHubCommitRepository.SaveAsync(repo, summary);
                        result.Add(summary);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Erro ao salvar commit {summary.Sha}: {ex.Message}");
                    }
                });

            hasMore = commits.Count == 100;
            page++;

        } while (hasMore);

        return result.ToList();
    }

    public static async Task<CommitDetails?> ObterDetalhesDoCommit(string repo, string sha)
    {
        var client = GitHubClientExternalService.Instance.Client;
        var owner = GitHubClientExternalService.Instance.Owner;
        var url = $"repos/{owner}/{repo}/commits/{sha}";
        var response = await client.GetAsync(url);

        if (!response.IsSuccessStatusCode)
        {
            Console.WriteLine($"Erro ao obter detalhes do commit {sha}: {response.StatusCode}");
            return null;
        }

        var json = await response.Content.ReadAsStringAsync();
        var details = JsonSerializer.Deserialize<CommitDetails>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        return details;
    }
}

public class RepositoriosService
{
    public RepositoriosService(GitHubRepoRepository repository)
    {
        Repository = repository;
    }

    GitHubRepoRepository Repository { get; }

    public async Task ImportarAsync(List<string> equipes)
    {
        var allRepos = new List<GitHubRepo>();
        int page = 1;
        bool hasNext;

        do
        {
            var uri = $"user/repos?per_page=100&page={page}&affiliation=owner,collaborator,organization_member";
            var response = await GitHubClientExternalService.Instance.Client.GetAsync(uri);

            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"Erro ao buscar repositórios na página {page}: {response.StatusCode}");
                return;
            }

            var json = await response.Content.ReadAsStringAsync();
            var repos = JsonSerializer.Deserialize<List<GitHubRepo>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (repos is not null)
                allRepos.AddRange(repos);

            hasNext = false;
            if (response.Headers.TryGetValues("Link", out var linkHeaders))
            {
                var linkHeader = linkHeaders.FirstOrDefault();
                if (linkHeader is not null && linkHeader.Contains("rel=\"next\""))
                {
                    hasNext = true;
                    page++;
                }
            }

        } while (hasNext);

        foreach (var repo in allRepos)
        {
            string repoName = $"{repo.Name}".ToLower();
            if (equipes.Any(s => repoName.Contains(s.ToLower())))
            {
                repo.Equipe = equipes.FirstOrDefault(s => repoName.Contains(s.ToLower()));
                await Repository.SaveAsync(repo);
            }
        }
    }
}

// === Program ===
GitHubRepoRepository gitHubRepoRepository = new();
GitHubCommitRepository gitHubCommitRepository = new();
const string EQUIPE = "md4";

await new RepositoriosService(gitHubRepoRepository).ImportarAsync(new List<string> { EQUIPE });

List<GitHubRepo> repositorios = await gitHubRepoRepository.GetAllPorEquipeAsync(EQUIPE);

CommitsService commitsService = new(new DateTime(2025, 01, 01), gitHubCommitRepository);

for (int i = 0; i < repositorios.Count; i++)
{
    GitHubRepo gitHubRepo = repositorios[i];
    Console.WriteLine($"{i + 1} / {repositorios.Count} - Analisando o " + gitHubRepo.Name);
    List<CommitSummary> historico = await commitsService.ObterAsync(gitHubRepo.Name);
    if (historico != null) { }
}

Console.WriteLine("Fim!");
