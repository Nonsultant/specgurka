using System.Text.Json;
using SpecGurka.GurkaSpec;

namespace VizGurka.Services;
public class GitHubActionFetcher
{
    private const int ArtifactsPerPage = 100;
    private const int MaxArtifactPages = 3;
    private const int RunsPerPage = 100;
    private const int MaxRunPages = 3;

    private readonly bool _debug;
    private readonly HttpClient _httpClient;
    private readonly GitHubFetcher.Config _config;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public GitHubActionFetcher(IConfiguration configuration, bool debug = false)
    {
        _config = new GitHubFetcher.Config();
        _config.GitHub = configuration.GetSection("GitHub").Get<GitHubFetcher.GitHubConfig>();
        _config.Path = configuration.GetSection("Path").Get<GitHubFetcher.PathConfig>();
        _debug = debug;
        _httpClient = new HttpClient();
    }

    public async Task RunAsync()
    {
        Log("Script started");

        if (!Directory.Exists(_config.Path.directoryPath))
        {
            Log($"Creating directory: {_config.Path.directoryPath}");
            Directory.CreateDirectory(_config.Path.directoryPath);
        }

        foreach (var repository in _config.GitHub.Repositories)
        {
            Log($"Processing repository: {repository}");
            var downloaded = await ProcessRepositoryAsync(repository);
            Log($"Downloaded {downloaded} new gurka artifact(s) for {repository}");
        }

        Log("Script execution completed");
    }

    private async Task<int> ProcessRepositoryAsync(string repository)
    {
        var defaultBranch = await GetDefaultBranchAsync(repository);
        if (defaultBranch == null)
        {
            Log($"Could not retrieve default branch for {repository}. Skipping.", "ERROR");
            return 0;
        }

        var gurkaArtifacts = await GetGurkaArtifactsAsync(repository, defaultBranch);
        if (gurkaArtifacts == null)
        {
            Log($"Could not list artifacts for {repository}. Skipping.", "ERROR");
            return 0;
        }

        var processedIds = GetProcessedArtifactIds(repository);

        // Artifact IDs are not ordered by creation time, so track every processed ID instead of a high-water mark.
        var newArtifacts = gurkaArtifacts
            .Where(a => !processedIds.Contains(a.Id))
            .OrderBy(a => a.CreatedAt)
            .ToList();

        Log($"Found {gurkaArtifacts.Count} gurka artifact(s) on '{defaultBranch}' for {repository}, {newArtifacts.Count} new");

        var newestPerWorkflow = await SelectNewestPerWorkflowAsync(repository, defaultBranch, newArtifacts);

        var downloaded = 0;
        foreach (var artifact in newArtifacts)
        {
            if (!newestPerWorkflow.Contains(artifact))
            {
                Log($"Skipping artifact {artifact.Id} from run {artifact.WorkflowRun?.Id}, superseded by a newer run of the same workflow");
                processedIds.Add(artifact.Id);
                continue;
            }

            Log($"Artifact - ID: {artifact.Id}, Name: {artifact.Name}, Run: {artifact.WorkflowRun?.Id}, Created: {artifact.CreatedAt:o}");

            if (await DownloadAndExtractArtifactAsync(repository, artifact))
            {
                processedIds.Add(artifact.Id);
                downloaded++;
            }
        }

        processedIds.IntersectWith(gurkaArtifacts.Select(a => a.Id));
        SaveProcessedArtifactIds(repository, processedIds);

        return downloaded;
    }

    // VizGurka only shows the latest run per product, so older artifacts from the same workflow are not worth downloading.
    private async Task<HashSet<GitHubFetcher.Artifact>> SelectNewestPerWorkflowAsync(
        string repository, string branch, List<GitHubFetcher.Artifact> artifacts)
    {
        var runIds = artifacts.Select(a => a.WorkflowRun!.Id).ToHashSet();
        var workflowIds = await GetWorkflowIdsAsync(repository, branch, runIds);

        // Unknown workflows are keyed by run ID so their artifacts are downloaded rather than skipped.
        return artifacts
            .GroupBy(a => (WorkflowId: workflowIds.GetValueOrDefault(a.WorkflowRun!.Id, a.WorkflowRun.Id), a.Name))
            .Select(group => group.MaxBy(a => a.CreatedAt)!)
            .ToHashSet();
    }

    private async Task<Dictionary<long, long>> GetWorkflowIdsAsync(string repository, string branch, HashSet<long> runIds)
    {
        var workflowIds = new Dictionary<long, long>();
        if (runIds.Count == 0)
            return workflowIds;

        try
        {
            for (var page = 1; page <= MaxRunPages && workflowIds.Count < runIds.Count; page++)
            {
                var url = $"https://api.github.com/repos/{repository}/actions/runs?branch={Uri.EscapeDataString(branch)}&per_page={RunsPerPage}&page={page}";
                var content = await GetStringAsync(url);
                var runsResponse = JsonSerializer.Deserialize<GitHubFetcher.WorkflowRunsResponse>(content, _jsonOptions);
                var runs = runsResponse?.WorkflowRuns ?? new List<GitHubFetcher.WorkflowRun>();

                foreach (var run in runs.Where(r => runIds.Contains(r.Id)))
                    workflowIds[run.Id] = run.WorkflowId;

                if (runs.Count < RunsPerPage)
                    break;
            }
        }
        catch (Exception ex)
        {
            Log($"Error listing workflow runs for {repository}: {ex.Message}", "ERROR");
        }

        foreach (var runId in runIds.Where(id => !workflowIds.ContainsKey(id)))
        {
            try
            {
                var content = await GetStringAsync($"https://api.github.com/repos/{repository}/actions/runs/{runId}");
                var run = JsonSerializer.Deserialize<GitHubFetcher.WorkflowRun>(content, _jsonOptions);
                if (run != null)
                    workflowIds[runId] = run.WorkflowId;
            }
            catch (Exception ex)
            {
                Log($"Error getting workflow run {runId} for {repository}: {ex.Message}", "ERROR");
            }
        }

        return workflowIds;
    }

    private async Task<string?> GetDefaultBranchAsync(string repository)
    {
        try
        {
            var content = await GetStringAsync($"https://api.github.com/repos/{repository}");
            var repositoryInfo = JsonSerializer.Deserialize<GitHubFetcher.RepositoryInfo>(content, _jsonOptions);
            return string.IsNullOrEmpty(repositoryInfo?.DefaultBranch) ? null : repositoryInfo.DefaultBranch;
        }
        catch (Exception ex)
        {
            Log($"Error getting default branch for {repository}: {ex.Message}", "ERROR");
            return null;
        }
    }

    private async Task<List<GitHubFetcher.Artifact>?> GetGurkaArtifactsAsync(string repository, string branch)
    {
        try
        {
            var gurkaArtifacts = new List<GitHubFetcher.Artifact>();

            for (var page = 1; page <= MaxArtifactPages; page++)
            {
                var url = $"https://api.github.com/repos/{repository}/actions/artifacts?per_page={ArtifactsPerPage}&page={page}";
                var content = await GetStringAsync(url);
                var artifactsResponse = JsonSerializer.Deserialize<GitHubFetcher.ArtifactsResponse>(content, _jsonOptions);
                var artifacts = artifactsResponse?.Artifacts ?? new List<GitHubFetcher.Artifact>();

                gurkaArtifacts.AddRange(artifacts.Where(a =>
                    a.Name != null &&
                    a.Name.Contains("gurka", StringComparison.OrdinalIgnoreCase) &&
                    !a.Expired &&
                    !string.IsNullOrEmpty(a.ArchiveDownloadUrl) &&
                    a.WorkflowRun?.HeadBranch == branch));

                if (artifacts.Count < ArtifactsPerPage)
                    break;
            }

            return gurkaArtifacts;
        }
        catch (Exception ex)
        {
            Log($"Error fetching artifacts for {repository}: {ex.Message}", "ERROR");
            return null;
        }
    }

    private async Task<bool> DownloadAndExtractArtifactAsync(string repository, GitHubFetcher.Artifact artifact)
    {
        try
        {
            var repoName = GetRepoName(repository);
            var zipFileName = $"{repoName}_{artifact.Name}_{artifact.Id}.zip";
            var outputPath = Path.Combine(_config.Path.directoryPath, zipFileName);

            Log($"Downloading artifact: {artifact.Name} ({artifact.Id})");

            using (var request = CreateRequest(artifact.ArchiveDownloadUrl))
            using (var response = await _httpClient.SendAsync(request))
            {
                response.EnsureSuccessStatusCode();

                using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await response.Content.CopyToAsync(fileStream);
            }

            Log($"Artifact downloaded to: {outputPath}");

            try
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(outputPath, _config.Path.directoryPath, true);
                Log($"Successfully extracted artifact contents to: {_config.Path.directoryPath}");
                return true;
            }
            finally
            {
                File.Delete(outputPath);
                Log($"Deleted ZIP file: {zipFileName}");
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to download/extract artifact {artifact.Id}: {ex.Message}", "ERROR");
            return false;
        }
    }

    private HashSet<long> GetProcessedArtifactIds(string repository)
    {
        var filePath = GetProcessedArtifactsFilePath(repository);

        try
        {
            if (!File.Exists(filePath))
            {
                Log($"No processed artifacts file found for {repository}. Starting from scratch.");
                return new HashSet<long>();
            }

            var data = JsonSerializer.Deserialize<GitHubFetcher.ProcessedArtifactsData>(File.ReadAllText(filePath));
            return new HashSet<long>(data?.ArtifactIds ?? new List<long>());
        }
        catch (Exception ex)
        {
            Log($"Error reading processed artifacts file for {repository}: {ex.Message}", "ERROR");
            return new HashSet<long>();
        }
    }

    private void SaveProcessedArtifactIds(string repository, HashSet<long> artifactIds)
    {
        try
        {
            var data = new GitHubFetcher.ProcessedArtifactsData { ArtifactIds = artifactIds.Order().ToList() };
            File.WriteAllText(GetProcessedArtifactsFilePath(repository), JsonSerializer.Serialize(data));
        }
        catch (Exception ex)
        {
            Log($"Failed to save processed artifacts file for {repository}: {ex.Message}", "ERROR");
        }
    }

    private string GetProcessedArtifactsFilePath(string repository) =>
        Path.Combine(_config.Path.directoryPath, $"{GetRepoName(repository)}ProcessedArtifacts.json");

    private async Task<string> GetStringAsync(string url)
    {
        Log($"API URL: {url}", "DEBUG");

        using var request = CreateRequest(url);
        using var response = await _httpClient.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();

        Log($"Response Status Code: {(int)response.StatusCode} - {response.StatusCode}", "DEBUG");
        Log($"Response Content: {content}", "DEBUG");

        response.EnsureSuccessStatusCode();
        return content;
    }

    private HttpRequestMessage CreateRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Authorization", $"token {_config.GitHub.Token}");
        request.Headers.Add("Accept", "application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.Add("User-Agent", "CSharp-GitHub-CLI");
        return request;
    }

    private string GetRepoName(string repository) => repository.Split('/')[1];

    private void Log(string message, string level = "INFO")
    {
        if (level == "DEBUG" && !_debug) return;
        Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}");
    }
}
