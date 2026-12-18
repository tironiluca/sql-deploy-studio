using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class GitReleaseTests
{
    private static GitReleaseService Service()=>new(new ConfigurationBuilder().Build());
    private static async Task<string> Git(string folder,params string[] args)=>(await GitProcess.RunAsync(null,folder,args,GitReleaseService.EnvironmentFor(""),CancellationToken.None)).Output.Trim();
    private static async Task<string> Commit(string folder,string message){await Git(folder,"add","--all");await Git(folder,"-c","user.name=Test","-c","user.email=test@localhost","commit","-qm",message);return await Git(folder,"rev-parse","HEAD");}

    [Fact]
    public async Task PinnedImportsKeepOriginalSqlAndRejectSymlinksAndHashMismatches()
    {
        using var folder=new GitFolder();await Git(folder.Path,"init","-q","-b","main");Directory.CreateDirectory(Path.Combine(folder.Path,"migrations"));
        const string sql="-- +migrate Up\nSELECT 1;\n-- +migrate Down\nSELECT 0;";
        await File.WriteAllTextAsync(Path.Combine(folder.Path,"migrations","0001_lookup.sql"),sql,new UTF8Encoding(false));
        var manifest=new GitReleaseManifest(1,[new("migrations/0001_lookup.sql",ReleaseService.Hash(sql))],new("Pinned"));
        await File.WriteAllTextAsync(Path.Combine(folder.Path,"release.json"),JsonSerializer.Serialize(manifest));var pinned=await Commit(folder.Path,"initial");
        await File.WriteAllTextAsync(Path.Combine(folder.Path,"migrations","0001_lookup.sql"),"DROP TABLE changed;");await Commit(folder.Path,"later");
        var imported=await Service().ReadPinnedAsync(folder.Path,pinned,"release.json","",CancellationToken.None,true);Assert.Equal(sql,Assert.Single(imported.Files).Content);
        var current=await Git(folder.Path,"rev-parse","HEAD");await Assert.ThrowsAsync<InvalidOperationException>(()=>Service().ReadPinnedAsync(folder.Path,current,"release.json","",CancellationToken.None,true));
        var blob=await Git(folder.Path,"hash-object","-w","release.json");await Git(folder.Path,"update-index","--add","--cacheinfo","120000,"+blob+",symlink.json");await Git(folder.Path,"-c","user.name=Test","-c","user.email=test@localhost","commit","-qm","symlink");
        var linked=await Git(folder.Path,"rev-parse","HEAD");await Assert.ThrowsAsync<InvalidOperationException>(()=>Service().ReadPinnedAsync(folder.Path,linked,"symlink.json","",CancellationToken.None,true));
    }
    [Fact]
    public async Task ReviewPublishingIsDeterministicKeepsMainUntouchedAndRejectsMovedBases()
    {
        using var folder=new GitFolder();await Git(folder.Path,"init","-q","-b","main");await File.WriteAllTextAsync(Path.Combine(folder.Path,"README.md"),"initial");var pinned=await Commit(folder.Path,"initial");
        var service=Service();var created=new DateTime(2026,10,19,12,0,0,DateTimeKind.Utc);GitMigrationFile[] files=[new("migrations/0001_generated.sql","SELECT N'Unicode é';\n")];
        var first=await service.PublishBranchAsync(folder.Path,pinned,"sql-deploy/review/test",files,"Review",created,"",CancellationToken.None,true,"main");
        var retry=await service.PublishBranchAsync(folder.Path,pinned,"sql-deploy/review/test",files,"Review",created,"",CancellationToken.None,true,"main");
        Assert.Equal(first,retry);Assert.Equal(pinned,await Git(folder.Path,"rev-parse","main"));Assert.Contains("Unicode é",await Git(folder.Path,"show",first+":migrations/0001_generated.sql"));
        await File.WriteAllTextAsync(Path.Combine(folder.Path,"README.md"),"later");await Commit(folder.Path,"later");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.PublishBranchAsync(folder.Path,pinned,"sql-deploy/review/new",files,"Review",created,"",CancellationToken.None,true,"main"));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.PublishBranchAsync(folder.Path,pinned,"sql-deploy/review/test",[new(files[0].Path,"other")],"Review",created,"",CancellationToken.None,true));
    }
    [Theory]
    [InlineData("main")][InlineData("HEAD")][InlineData("abc123")][InlineData("--upload-pack=evil")]
    public void ImportsRequireFullCommitHashes(string value)=>Assert.Throws<InvalidOperationException>(()=>GitReleaseService.ValidateCommit(value));
    [Theory]
    [InlineData("../release.json")][InlineData("/absolute.sql")][InlineData("a/../../b.sql")][InlineData("a/.git/config")][InlineData("C:/file.sql")]
    public void RepositoryPathsCannotEscapeOrReadGitInternals(string value)=>Assert.Throws<InvalidOperationException>(()=>GitReleaseService.ValidatePath(value));
    [Fact]
    public async Task PullRequestRetriesReuseAnExistingDraftAndNewRequestsUseProviderContracts()
    {
        var handler=new ProviderHandler();using var http=new HttpClient(handler);
        var azure=await GitReleaseService.OpenPullRequestAsync(http,"https://dev.azure.com/org/project/_git/repo","sql-deploy/review/test","main","Review","secret",CancellationToken.None);
        Assert.Equal("https://dev.azure.com/org/project/_git/repo/pullrequest/42",azure);Assert.True(handler.Posted!.Value.GetProperty("isDraft").GetBoolean());
        Assert.Equal("refs/heads/main",handler.Posted.Value.GetProperty("targetRefName").GetString());
        handler.Existing=true;handler.Posted=null;await GitReleaseService.OpenPullRequestAsync(http,"https://github.com/owner/repo.git","sql-deploy/review/test","main","Review","secret",CancellationToken.None);
        Assert.Null(handler.Posted);
    }
    private sealed class ProviderHandler:HttpMessageHandler {
        public bool Existing;public JsonElement? Posted;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) {
            var azure=request.RequestUri!.Host=="dev.azure.com";
            if(request.Method==HttpMethod.Post)Posted=JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            var body=request.Method==HttpMethod.Get?(azure?"{\"value\":[]}":Existing?"[{\"html_url\":\"https://github.com/owner/repo/pull/1\"}]":"[]"):"{\"pullRequestId\":42}";
            return new(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")};
        }
    }
    private sealed class GitFolder:IDisposable {
        private readonly TempFolder folder=new();public string Path=>folder.Path;
        public void Dispose(){foreach(var file in Directory.EnumerateFiles(Path,"*",SearchOption.AllDirectories))File.SetAttributes(file,FileAttributes.Normal);folder.Dispose();}
    }
}
