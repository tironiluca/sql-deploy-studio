using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed class GitReleaseService(IConfiguration configuration)
{
    internal const string HttpClientName="git-releases";
    internal static void ValidateCommit(string commit) {
        if(commit is null || !Regex.IsMatch(commit,"^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\\z"))throw new InvalidOperationException("Pin a full 40- or 64-character commit SHA; branch and tag names are not release sources.");
    }
    internal static string ValidatePath(string path) {
        if(path is null || path.Length is 0 or >240 || !Regex.IsMatch(path,"^[A-Za-z0-9][A-Za-z0-9_./-]*\\z") || path.Contains("..",StringComparison.Ordinal) || path.Split('/').Any(p=>p.Length==0 || p=="." || p.Equals(".git",StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("Use a bounded repository-relative path without traversal or Git internals.");
        return path;
    }
    internal static void ValidateBranch(string branch) {
        if(branch is null || !Regex.IsMatch(branch,"^[A-Za-z0-9][A-Za-z0-9_./-]{0,179}\\z") || branch.Contains("..",StringComparison.Ordinal) || branch.Contains("//",StringComparison.Ordinal) || branch.EndsWith('/') || branch.EndsWith('.') || branch.Split('/').Any(p=>p.EndsWith(".lock",StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("Choose a valid target branch name.");
    }
    internal static string ValidateUrl(string url) {
        var normalized=GitRepositoryValidation.NormalizeHttpsUrl(url);var uri=new Uri(normalized);
        if(uri.Query.Length>0 || uri.Fragment.Length>0 || normalized.Length>300)throw new InvalidOperationException("Use an HTTPS repository URL without query credentials or fragments.");
        return normalized;
    }
    internal static Dictionary<string,string?> EnvironmentFor(string token) {
        var env=GitProcess.BasicAuthEnv(token);
        env["GIT_CONFIG_NOSYSTEM"]="1";env["GIT_CONFIG_GLOBAL"]=OperatingSystem.IsWindows()?"NUL":"/dev/null";env["GIT_CONFIG_PARAMETERS"]=null;
        return env;
    }
    private Task<(int ExitCode,string Output)> Git(string folder,string[] args,IDictionary<string,string?> env,CancellationToken ct,string? input=null)=>GitProcess.RunAsync(configuration["SchemaPolling:GitExecutable"],folder,args,env,ct,standardInput:input);
    private static string Folder(){var path=Path.Combine(Path.GetTempPath(),"sqldeploy-release-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(path);return path;}
    private static void Remove(string path){try{foreach(var file in Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories))File.SetAttributes(file,FileAttributes.Normal);Directory.Delete(path,true);}catch(IOException){}catch(UnauthorizedAccessException){}}

    internal async Task<(GitReleaseManifest Manifest,GitMigrationFile[] Files)> ReadPinnedAsync(string repository,string commit,string manifestPath,string token,CancellationToken ct,bool localFixture=false)
    {
        ValidateCommit(commit);ValidatePath(manifestPath);if(!localFixture)repository=ValidateUrl(repository);
        var folder=Folder();var env=EnvironmentFor(token);
        try {
            await Git(folder,["init","--bare","--quiet",..commit.Length==64?new[]{"--object-format=sha256"}:Array.Empty<string>()],env,ct);
            await Git(folder,["remote","add","origin",repository],env,ct);await Git(folder,["fetch","--quiet","--depth=1","--no-tags","--recurse-submodules=no","origin",commit],env,ct);
            if((await Git(folder,["rev-parse","FETCH_HEAD^{commit}"],env,ct)).Output.Trim()!=commit.ToLowerInvariant())throw new InvalidOperationException("Fetched revision does not match the pinned commit.");
            async Task<string> Blob(string path) {
                ValidatePath(path);var entry=(await Git(folder,["ls-tree",commit,"--",path],env,ct)).Output;
                if(!(entry.StartsWith("100644 blob ",StringComparison.Ordinal) || entry.StartsWith("100755 blob ",StringComparison.Ordinal)))throw new InvalidOperationException("Release inputs must be regular Git blobs, never symlinks or submodules.");
                var size=long.Parse((await Git(folder,["cat-file","-s",commit+":"+path],env,ct)).Output.Trim());
                if(size>1_000_000)throw new InvalidOperationException("A Git release input exceeds 1 MB.");
                return (await Git(folder,["show",commit+":"+path],env,ct)).Output;
            }
            var manifest=JsonSerializer.Deserialize<GitReleaseManifest>(await Blob(manifestPath),new JsonSerializerOptions{PropertyNameCaseInsensitive=true}) ?? throw new InvalidOperationException("Release manifest is empty.");
            if(manifest.FormatVersion!=1 || manifest.Release is null || manifest.Files is not {Length:>0 and <=200} || manifest.Files.Any(f=>f is null))throw new InvalidOperationException("Use release manifest version 1 with 1–200 hashed SQL files and release definitions.");
            var files=new List<GitMigrationFile>();var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var total=0;
            foreach(var file in manifest.Files) {
                ValidatePath(file.Path);var name=Path.GetFileName(file.Path);
                if(!name.EndsWith(".sql",StringComparison.OrdinalIgnoreCase) || !names.Add(name) || name.Length>180 || Regex.IsMatch(name.Split('.')[0],"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$",RegexOptions.IgnoreCase))throw new InvalidOperationException("SQL inputs need distinct, portable .sql file names.");
                var content=await Blob(file.Path);total+=content.Length;
                if(total>8_000_000 || ReleaseService.Hash(content)!=file.Sha256?.ToLowerInvariant())throw new InvalidOperationException("A release file hash does not match its manifest or the library exceeds 8 MB.");
                files.Add(new(name,content));
            }
            return (manifest,files.ToArray());
        } finally {Remove(folder);}
    }

    internal async Task<string> PublishBranchAsync(string repository,string baseCommit,string branch,GitMigrationFile[] files,string title,DateTime created,string token,CancellationToken ct,bool localFixture=false,string? expectedTargetBranch=null,Func<Task>? beforePush=null)
    {
        ValidateCommit(baseCommit);ValidateBranch(branch);if(!localFixture)repository=ValidateUrl(repository);
        if(files.Length is 0 or >201 || files.Any(f=>!ValidatePath(f.Path).StartsWith("migrations/",StringComparison.Ordinal) && f.Path!="sql-deploy/release.json"))throw new InvalidOperationException("Publish selected migrations and their executable release manifest in the declared delivery scope.");
        var folder=Folder();var env=EnvironmentFor(token);
        env["GIT_AUTHOR_NAME"]="SQL Deploy";env["GIT_AUTHOR_EMAIL"]="sqldeploy@localhost";env["GIT_COMMITTER_NAME"]="SQL Deploy";env["GIT_COMMITTER_EMAIL"]="sqldeploy@localhost";
        env["GIT_AUTHOR_DATE"]=created.ToUniversalTime().ToString("O");env["GIT_COMMITTER_DATE"]=env["GIT_AUTHOR_DATE"];
        try {
            await Git(folder,["init","--bare","--quiet",..baseCommit.Length==64?new[]{"--object-format=sha256"}:Array.Empty<string>()],env,ct);
            await Git(folder,["remote","add","origin",repository],env,ct);await Git(folder,["fetch","--quiet","--depth=1","--no-tags","--recurse-submodules=no","origin",baseCommit],env,ct);
            await Git(folder,["read-tree",baseCommit],env,ct);
            foreach(var file in files.OrderBy(f=>f.Path,StringComparer.Ordinal)) {
                var blob=(await Git(folder,["hash-object","-w","--stdin"],env,ct,file.Content)).Output.Trim();
                await Git(folder,["update-index","--add","--cacheinfo","100644,"+blob+","+file.Path],env,ct);
            }
            var tree=(await Git(folder,["write-tree"],env,ct)).Output.Trim();
            var commit=(await Git(folder,["commit-tree",tree,"-p",baseCommit,"-m",title],env,ct)).Output.Trim();
            var remote=(await Git(folder,["ls-remote","--heads","origin","refs/heads/"+branch],env,ct)).Output.Trim();
            if(remote.Length>0 && !remote.StartsWith(commit+"\t",StringComparison.Ordinal))throw new InvalidOperationException("The review branch already contains another commit; it will not be overwritten.");
            if(remote.Length==0 && expectedTargetBranch is not null) {
                ValidateBranch(expectedTargetBranch);
                var target=(await Git(folder,["ls-remote","--heads","origin","refs/heads/"+expectedTargetBranch],env,ct)).Output;
                if(!target.StartsWith(baseCommit+"\t",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("The target branch moved from the reviewed base commit. Prepare a new delivery.");
            }
            if(beforePush is not null)await beforePush();
            InvalidOperationException? refused=null;
            // The host refuses to create a branch that appeared after Git read the remote. An earlier attempt of this
            // delivery may have pushed this same commit, so the branch below decides, not the refusal.
            try{await Git(folder,["push","--quiet","origin",commit+":refs/heads/"+branch],env,ct);}
            catch(InvalidOperationException ex) when(ex.Message.Contains("[remote rejected]",StringComparison.Ordinal)){refused=ex;}
            var confirmed=(await Git(folder,["ls-remote","--heads","origin","refs/heads/"+branch],env,ct)).Output;
            if(!confirmed.StartsWith(commit+"\t",StringComparison.Ordinal))throw refused ?? new InvalidOperationException("The remote review branch could not be confirmed. Retry this delivery.");
            return commit;
        }finally{Remove(folder);}
    }

    internal static (string Provider,string Api,string Web,string Owner) PullRequestEndpoint(string repository)
    {
        var uri=new Uri(ValidateUrl(repository));var parts=uri.AbsolutePath.Trim('/').Split('/');
        if(uri.Host.Equals("dev.azure.com",StringComparison.OrdinalIgnoreCase) && parts.Length==4 && parts[2]=="_git")return("AzureDevOps",$"https://dev.azure.com/{parts[0]}/{parts[1]}/_apis/git/repositories/{parts[3]}/pullrequests?api-version=7.1",repository,parts[0]);
        if(uri.Host.Equals("github.com",StringComparison.OrdinalIgnoreCase) && parts.Length==2){var repo=parts[1].EndsWith(".git",StringComparison.Ordinal)?parts[1][..^4]:parts[1];return("GitHub",$"https://api.github.com/repos/{parts[0]}/{repo}/pulls",$"https://github.com/{parts[0]}/{repo}",parts[0]);}
        throw new InvalidOperationException("Draft pull requests currently support dev.azure.com and github.com repositories.");
    }
    internal static async Task<string> OpenPullRequestAsync(HttpClient http,string repository,string sourceBranch,string targetBranch,string title,string token,CancellationToken ct)
    {
        var endpoint=PullRequestEndpoint(repository);ValidateBranch(sourceBranch);ValidateBranch(targetBranch);
        var azure=endpoint.Provider=="AzureDevOps";var separator=azure?"&":"?";
        var query=azure?"searchCriteria.status=all&searchCriteria.sourceRefName="+Uri.EscapeDataString("refs/heads/"+sourceBranch)+"&searchCriteria.targetRefName="+Uri.EscapeDataString("refs/heads/"+targetBranch):"state=all&head="+Uri.EscapeDataString(endpoint.Owner+":"+sourceBranch)+"&base="+Uri.EscapeDataString(targetBranch);
        async Task<JsonElement> Send(HttpMethod method,string url,object? body=null) {
            using var request=new HttpRequestMessage(method,url);request.Headers.UserAgent.ParseAdd("SQLDeploy/1.0");
            request.Headers.Authorization=azure?new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(":"+token))):new AuthenticationHeaderValue("Bearer",token);
            if(!azure){request.Headers.Accept.ParseAdd("application/vnd.github+json");request.Headers.Add("X-GitHub-Api-Version","2026-03-10");}
            if(body is not null)request.Content=JsonContent.Create(body);
            using var response=await http.SendAsync(request,ct);
            if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Pull request API returned HTTP {(int)response.StatusCode}. The review branch is retained; retry after checking repository permission.");
            return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
        }
        string link;
        try {
            async Task<JsonElement?> Find() {
                var found=await Send(HttpMethod.Get,endpoint.Api+separator+query);var entries=azure?found.GetProperty("value"):found;
                if(entries.ValueKind!=JsonValueKind.Array)throw new JsonException();
                return entries.GetArrayLength()>0?entries[0]:null;
            }
            Task<JsonElement> Create()=>Send(HttpMethod.Post,endpoint.Api,azure?(object)new{sourceRefName="refs/heads/"+sourceBranch,targetRefName="refs/heads/"+targetBranch,title,isDraft=true,description="Generated SQL Deploy migrations. Review SQL and validation evidence before merging."}:new{head=sourceBranch,@base=targetBranch,title,draft=true,body="Generated SQL Deploy migrations. Review SQL and validation evidence before merging."});
            JsonElement pull;
            if(await Find() is {} existing)pull=existing;
            else try{pull=await Create();}
            // The host refuses a second pull request for this branch. An earlier attempt may just have opened it.
            catch(InvalidOperationException){if(await Find() is not {} opened)throw;pull=opened;}
            link=azure?endpoint.Web.TrimEnd('/')+"/pullrequest/"+pull.GetProperty("pullRequestId").GetInt32():pull.GetProperty("html_url").GetString()!;
        }catch(Exception ex) when(ex is JsonException or KeyNotFoundException) {
            // For example a sign-in page: Azure DevOps sends one, with a success status, for a token it does not accept.
            throw new InvalidOperationException("The pull request API did not return the expected data. The review branch is retained; check that the repository token is valid and may create pull requests, then retry.");
        }
        if(!Uri.TryCreate(link,UriKind.Absolute,out var url) || url.Scheme!="https" || url.Host!=new Uri(endpoint.Web).Host)throw new InvalidOperationException("The pull request response contains an invalid review URL.");
        return link;
    }
}
