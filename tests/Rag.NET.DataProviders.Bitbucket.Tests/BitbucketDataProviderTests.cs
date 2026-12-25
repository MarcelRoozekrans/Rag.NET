using System.Net;
using System.Text;
using Rag.NET.DataProviders.Bitbucket;
using Rag.NET.DataProviders.Testing;
using Rag.NET.Models;
using Xunit;
using ZeroAlloc.Rest;
using ZeroAlloc.Rest.SystemTextJson;

namespace Rag.NET.DataProviders.Bitbucket.Tests;

public sealed class BitbucketDataProviderTests
{
    private static readonly IRestSerializer JsonSerializer = new SystemTextJsonSerializer(BitbucketJsonContext.Default.Options);

    private static BitbucketDataProvider MakeProvider(
        string sourceJson,
        BitbucketOptions? options = null,
        string urlKey = "/src/")
    {
        var handler = new FakeHandler(new Dictionary<string, string>(StringComparer.Ordinal)
            { [urlKey] = sourceJson });
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var api = new BitbucketApiClient(http, JsonSerializer);
        var rawHttp = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        return new BitbucketDataProvider(api, rawHttp, options ?? new BitbucketOptions
        {
            Workspace = "myteam",
            RepoSlug  = "myrepo"
        });
    }

    /// <summary>Overload that supports two-page pagination scenarios.</summary>
    private static BitbucketDataProvider MakeProvider(
        string page1Json,
        string page2Json,
        BitbucketOptions? options = null,
        string urlKey = "/src/")
    {
        var handler = new FakeHandler(
            new Dictionary<string, string>(StringComparer.Ordinal) { [urlKey] = page1Json },
            page2Responses: new Dictionary<string, string>(StringComparer.Ordinal) { [urlKey] = page2Json });
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var api = new BitbucketApiClient(http, JsonSerializer);
        var rawHttp = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        return new BitbucketDataProvider(api, rawHttp, options ?? new BitbucketOptions
        {
            Workspace = "myteam",
            RepoSlug  = "myrepo"
        });
    }

    [Fact]
    public void Constructor_NullApi_Throws()
    {
        var http = new HttpClient { BaseAddress = new Uri("https://api.bitbucket.org") };
        Assert.Throws<ArgumentNullException>(() =>
            new BitbucketDataProvider(null!, http, new BitbucketOptions
            {
                Workspace = "myteam",
                RepoSlug  = "myrepo"
            }));
    }

    [Fact]
    public void Constructor_NullHttpClient_Throws()
    {
        var handler = new FakeHandler(new Dictionary<string, string>(StringComparer.Ordinal));
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var api = new BitbucketApiClient(http, JsonSerializer);
        Assert.Throws<ArgumentNullException>(() =>
            new BitbucketDataProvider(api, null!, new BitbucketOptions
            {
                Workspace = "myteam",
                RepoSlug  = "myrepo"
            }));
    }

    [Fact]
    public async Task GetFilesAsync_FullTraversal_YieldsFiles()
    {
        const string json = """
            {
              "values": [
                { "path": "docs/readme.md", "type": "commit_file", "size": 42, "commit": { "hash": "abc123" } },
                { "path": "src/app.cs",     "type": "commit_file", "size": 99, "commit": { "hash": "def456" } },
                { "path": "src",            "type": "commit_directory", "size": null, "commit": null }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(json);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("readme.md", results[0].Value.FileName);
        Assert.Equal("docs/readme.md", results[0].Value.Id);
        Assert.Equal("abc123", results[0].Value.ETag);
        Assert.Equal("app.cs", results[1].Value.FileName);
    }

    /// <summary>
    /// Phase 4.10 Task 5: investigated and left unset, not an oversight — see the remarks on
    /// <c>BitbucketDataProvider.ToHandle</c>. The src-listing's embedded <c>commit</c> object
    /// carries only <c>hash</c> (as this fixture reflects); confirming whether Bitbucket ever
    /// widens that shape would need live API access, and even a confirmed date there would
    /// still require a second per-file API call to the full commit resource to obtain — out of
    /// scope for this task. Both fields stay null.
    /// </summary>
    [Fact]
    public async Task GetFilesAsync_FullTraversal_NoTimestampAvailable_LeavesBothUnset()
    {
        const string json = """
            {
              "values": [
                { "path": "docs/readme.md", "type": "commit_file", "size": 42, "commit": { "hash": "abc123" } }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(json);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Null(results[0].Value.CreatedAt);
        Assert.Null(results[0].Value.UpdatedAt);
    }

    [Fact]
    public async Task GetFilesAsync_DeltaTraversal_SkipsRemovedFiles()
    {
        const string json = """
            {
              "values": [
                { "status": "added",    "new": { "path": "new-file.md" } },
                { "status": "modified", "new": { "path": "changed.md" } },
                { "status": "removed",  "new": null },
                { "status": "renamed",  "new": { "path": "renamed.md" } }
              ],
              "next": null
            }
            """;
        var opts = new BitbucketOptions
        {
            Workspace             = "myteam",
            RepoSlug              = "myrepo",
            LastIngestedCommitHash = "aaa111"
        };
        var sut = MakeProvider(json, opts, urlKey: "/diffstat/");

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, results.Count);
        Assert.Equal("new-file.md", results[0].Value.FileName);
        Assert.Equal("changed.md", results[1].Value.FileName);
        Assert.Equal("renamed.md", results[2].Value.FileName);
    }

    [Fact]
    public async Task GetFilesAsync_ExtensionFilter_ExcludesNonMatching()
    {
        const string json = """
            {
              "values": [
                { "path": "readme.md",  "type": "commit_file", "size": 10, "commit": { "hash": "aaa" } },
                { "path": "image.png",  "type": "commit_file", "size": 20, "commit": { "hash": "bbb" } },
                { "path": "code.cs",    "type": "commit_file", "size": 30, "commit": { "hash": "ccc" } }
              ],
              "next": null
            }
            """;
        var opts = new BitbucketOptions
        {
            Workspace  = "myteam",
            RepoSlug   = "myrepo",
            Extensions = [".md"]
        };
        var sut = MakeProvider(json, opts);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        Assert.Equal("readme.md", results[0].Value.FileName);
    }

    [Fact]
    public async Task GetFilesAsync_CancellationRequested_Throws()
    {
        const string json = """
            {
              "values": [
                { "path": "a.md", "type": "commit_file", "size": 1, "commit": { "hash": "h1" } },
                { "path": "b.md", "type": "commit_file", "size": 2, "commit": { "hash": "h2" } }
              ],
              "next": "https://api.bitbucket.org/2.0/repositories/t/r/src/main/?page=2"
            }
            """;
        var sut = MakeProvider(json);

        using var cts = new CancellationTokenSource();
        var count = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in sut.GetFilesAsync(cts.Token))
            {
                count++;
                if (count == 1)
                    cts.Cancel(); // cancel after first item
            }
        });

        Assert.Equal(1, count);
    }

    // -----------------------------------------------------------------------
    // New comprehensive tests
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetFilesAsync_FullTraversal_SkipsDirectories()
    {
        const string json = """
            {
              "values": [
                { "path": "src",        "type": "commit_directory", "size": null, "commit": null },
                { "path": "src/app.cs", "type": "commit_file",     "size": 50,   "commit": { "hash": "aaa" } },
                { "path": "docs",       "type": "commit_directory", "size": null, "commit": null }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(json);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        Assert.Equal("src/app.cs", results[0].Value.Id);
    }

    [Fact]
    public async Task GetFilesAsync_FullTraversal_Pagination()
    {
        const string page1 = """
            {
              "values": [
                { "path": "file1.cs", "type": "commit_file", "size": 10, "commit": { "hash": "aaa" } }
              ],
              "next": "https://api.bitbucket.org/2.0/repositories/myteam/myrepo/src/main/?page=2"
            }
            """;
        const string page2 = """
            {
              "values": [
                { "path": "file2.cs", "type": "commit_file", "size": 20, "commit": { "hash": "bbb" } }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(page1, page2);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("file1.cs", results[0].Value.FileName);
        Assert.Equal("file2.cs", results[1].Value.FileName);
    }

    [Fact]
    public async Task GetFilesAsync_DeltaTraversal_Pagination()
    {
        const string page1 = """
            {
              "values": [
                { "status": "added", "new": { "path": "a.cs" } }
              ],
              "next": "https://api.bitbucket.org/2.0/repositories/myteam/myrepo/diffstat/x..main?page=2"
            }
            """;
        const string page2 = """
            {
              "values": [
                { "status": "modified", "new": { "path": "b.cs" } }
              ],
              "next": null
            }
            """;
        var opts = new BitbucketOptions
        {
            Workspace             = "myteam",
            RepoSlug              = "myrepo",
            LastIngestedCommitHash = "x"
        };
        var sut = MakeProvider(page1, page2, opts, urlKey: "/diffstat/");

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("a.cs", results[0].Value.FileName);
        Assert.Equal("b.cs", results[1].Value.FileName);
    }

    [Fact]
    public async Task GetFilesAsync_DeltaTraversal_SkipsRenamedOldPath()
    {
        // "renamed" status: old path is gone, new path is the current location.
        // The provider should yield the NEW path, not the old.
        const string json = """
            {
              "values": [
                { "status": "renamed", "new": { "path": "new-location/file.cs" } }
              ],
              "next": null
            }
            """;
        var opts = new BitbucketOptions
        {
            Workspace             = "myteam",
            RepoSlug              = "myrepo",
            LastIngestedCommitHash = "prev"
        };
        var sut = MakeProvider(json, options: opts, urlKey: "/diffstat/");

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        Assert.Equal("new-location/file.cs", results[0].Value.Id);
        Assert.Equal("file.cs", results[0].Value.FileName);
    }

    [Fact]
    public async Task GetFilesAsync_EmptySource_YieldsNothing()
    {
        const string json = """
            {
              "values": [],
              "next": null
            }
            """;
        var sut = MakeProvider(json);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Empty(results);
    }

    [Fact]
    public async Task GetFilesAsync_EmptyDiffstat_YieldsNothing()
    {
        const string json = """
            {
              "values": [],
              "next": null
            }
            """;
        var opts = new BitbucketOptions
        {
            Workspace             = "myteam",
            RepoSlug              = "myrepo",
            LastIngestedCommitHash = "aaa"
        };
        var sut = MakeProvider(json, opts, urlKey: "/diffstat/");

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Empty(results);
    }

    [Fact]
    public async Task GetFilesAsync_ContentReadable()
    {
        const string json = """
            {
              "values": [
                { "path": "hello.txt", "type": "commit_file", "size": 5, "commit": { "hash": "abc" } }
              ],
              "next": null
            }
            """;
        const string fileContent = "Hello, World!";
        var handler = new FakeHandler(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/src/"] = json
        }, rawContent: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["hello.txt"] = fileContent
        });
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var api = new BitbucketApiClient(http, JsonSerializer);
        var rawHttp = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var sut = new BitbucketDataProvider(api, rawHttp, new BitbucketOptions
        {
            Workspace = "myteam",
            RepoSlug  = "myrepo"
        });

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        await using var stream = await results[0].Value.OpenContentAsync(TestContext.Current.CancellationToken);
        using var reader = new StreamReader(stream);
        var content = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.Equal(fileContent, content);
    }

    [Fact]
    public async Task AStalledRawFileBody_TimesOutWithinHttpClientTimeout()
    {
        // #1012: the raw file is read with ResponseHeadersRead, so HttpClient.Timeout stops at the
        // headers. The stream must bound each read itself.
        const string json = """
            {
              "values": [
                { "path": "big.bin", "type": "commit_file", "size": 5, "commit": { "hash": "abc" } }
              ],
              "next": null
            }
            """;
        var listing = new FakeHandler(new Dictionary<string, string>(StringComparer.Ordinal) { ["/src/"] = json });
        using var http = new HttpClient(listing) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var api = new BitbucketApiClient(http, JsonSerializer);
        using var rawHttp = new HttpClient(new StalledRawHandler())
        {
            BaseAddress = new Uri("https://api.bitbucket.org"),
            Timeout     = TimeSpan.FromMilliseconds(200)
        };
        var sut = new BitbucketDataProvider(api, rawHttp, new BitbucketOptions
        {
            Workspace = "myteam",
            RepoSlug  = "myrepo"
        });
        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var file = Assert.Single(results).Value;

        // The guard fires only if the stream fails to time out on its own.
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<TaskCanceledException>(async () =>
        {
            await using var stream = await file.OpenContentAsync(guard.Token);
            await stream.CopyToAsync(Stream.Null, guard.Token);
        });

        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.False(guard.IsCancellationRequested);
    }

    [Fact]
    public async Task GetFilesAsync_ETagFromSourceEntry()
    {
        const string json = """
            {
              "values": [
                { "path": "a.cs", "type": "commit_file", "size": 1, "commit": { "hash": "deadbeef" } }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(json);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        Assert.Equal("deadbeef", results[0].Value.ETag);
    }

    [Fact]
    public async Task GetFilesAsync_FileNameIsLastPathSegment()
    {
        const string json = """
            {
              "values": [
                { "path": "src/deep/nested/main.cs", "type": "commit_file", "size": 1, "commit": { "hash": "h1" } }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(json);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        Assert.Equal("main.cs", results[0].Value.FileName);
        Assert.Equal("src/deep/nested/main.cs", results[0].Value.Id);
    }

    [Fact]
    public async Task GetFilesAsync_CustomRef_UsedInSourceUrl()
    {
        const string json = """
            {
              "values": [
                { "path": "a.cs", "type": "commit_file", "size": 1, "commit": { "hash": "h1" } }
              ],
              "next": null
            }
            """;
        var opts = new BitbucketOptions
        {
            Workspace = "myteam",
            RepoSlug  = "myrepo",
            Ref       = "develop"
        };
        // Use "/develop/" as urlKey — the source URL will contain the ref in the path
        var sut = MakeProvider(json, opts, urlKey: "/develop/");

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        Assert.Equal("a.cs", results[0].Value.FileName);
    }

    [Fact]
    public async Task GetFilesAsync_HttpFailure_PropagatesError()
    {
        var handler = new FakeHandler(new Dictionary<string, string>(StringComparer.Ordinal),
            statusCode: HttpStatusCode.Unauthorized);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var api = new BitbucketApiClient(http, JsonSerializer);
        var rawHttp = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var sut = new BitbucketDataProvider(api, rawHttp, new BitbucketOptions
        {
            Workspace = "myteam",
            RepoSlug  = "myrepo"
        });

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        Assert.True(results[0].IsFailure);
        var error = Assert.IsType<RagError.HttpFailed>(results[0].Error);
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Fact]
    public async Task GetFilesAsync_DeltaHttpFailure_PropagatesError()
    {
        var handler = new FakeHandler(new Dictionary<string, string>(StringComparer.Ordinal),
            statusCode: HttpStatusCode.Forbidden);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var api = new BitbucketApiClient(http, JsonSerializer);
        var rawHttp = new HttpClient(handler) { BaseAddress = new Uri("https://api.bitbucket.org") };
        var sut = new BitbucketDataProvider(api, rawHttp, new BitbucketOptions
        {
            Workspace             = "myteam",
            RepoSlug              = "myrepo",
            LastIngestedCommitHash = "abc"
        });

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        _ = Assert.Single(results);
        Assert.True(results[0].IsFailure);
        var error = Assert.IsType<RagError.HttpFailed>(results[0].Error);
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Metadata — the exact keys and values this connector emits
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetFilesAsync_FullTraversal_EmitsPathRepoAndRef()
    {
        const string json = """
            {
              "values": [
                { "path": "docs/readme.md", "type": "commit_file", "size": 42, "commit": { "hash": "abc123" } }
              ],
              "next": null
            }
            """;
        var opts = new BitbucketOptions
        {
            Workspace = "myteam",
            RepoSlug  = "myrepo",
            Ref       = "develop",
        };
        var sut = MakeProvider(json, opts, urlKey: "/develop/");

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var metadata = Assert.Single(results).Value.Metadata;
        Assert.NotNull(metadata);
        Assert.Equal("docs/readme.md", metadata["path"]);
        Assert.Equal("myteam/myrepo",  metadata["repo"]);
        Assert.Equal("develop",        metadata["ref"]);
        // A source listing has no notion of change — the key must be absent, not empty.
        Assert.False(metadata.ContainsKey("change_status"));
        Assert.Equal(3, metadata.Count);
        MetadataContract.AssertValid(results[0].Value);
    }

    [Theory]
    [InlineData("added",    "added")]
    [InlineData("modified", "modified")]
    [InlineData("renamed",  "renamed")]
    public async Task GetFilesAsync_DeltaTraversal_NormalisesChangeStatus(
        string bitbucketStatus, string expected)
    {
        var json = $$"""
            {
              "values": [
                { "status": "{{bitbucketStatus}}", "new": { "path": "file.md" } }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(json, MakeDeltaOptions(), urlKey: "/diffstat/");

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var metadata = Assert.Single(results).Value.Metadata;
        Assert.NotNull(metadata);
        Assert.Equal(expected,        metadata["change_status"]);
        Assert.Equal("file.md",       metadata["path"]);
        Assert.Equal("myteam/myrepo", metadata["repo"]);
        Assert.Equal("main",          metadata["ref"]);
        Assert.Equal(4, metadata.Count);
        MetadataContract.AssertValid(results[0].Value);
    }

    [Fact]
    public async Task GetFilesAsync_DeltaTraversal_UnmappedStatus_OmitsChangeStatus()
    {
        // A status outside the vocabulary is omitted rather than forwarded as a vendor string
        // the other connectors cannot produce.
        const string json = """
            {
              "values": [
                { "status": "merge conflict", "new": { "path": "file.md" } }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(json, MakeDeltaOptions(), urlKey: "/diffstat/");

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var metadata = Assert.Single(results).Value.Metadata;
        Assert.NotNull(metadata);
        Assert.False(metadata.ContainsKey("change_status"));
        Assert.Equal(3, metadata.Count);
        MetadataContract.AssertValid(results[0].Value);
    }

    [Fact]
    public async Task GetFilesAsync_AllEntriesSatisfyMetadataContract()
    {
        const string json = """
            {
              "values": [
                { "path": "docs/readme.md", "type": "commit_file", "size": 42, "commit": { "hash": "abc123" } },
                { "path": "src/app.cs",     "type": "commit_file", "size": 99, "commit": { "hash": "def456" } }
              ],
              "next": null
            }
            """;
        var sut = MakeProvider(json);

        var results = await sut.GetFilesAsync(TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        MetadataContract.AssertAll(results.Select(r => r.Value));
    }

    private static BitbucketOptions MakeDeltaOptions() => new()
    {
        Workspace              = "myteam",
        RepoSlug               = "myrepo",
        LastIngestedCommitHash = "aaa111",
    };
}

// ---------------------------------------------------------------------------
// Test infrastructure — fake HTTP handlers
// ---------------------------------------------------------------------------

/// <summary>Answers every request with a body that yields a prefix and then stalls.</summary>
file sealed class StalledRawHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Rag.NET.DataProviders.Web.Tests.StalledBodyContent.Response("partial"));
}

/// <summary>
/// Returns canned JSON responses keyed by URL substring, so tests never hit the network.
/// Supports pagination via the <c>paginatedResponses</c> constructor overload,
/// raw file content via the <c>rawContent</c> parameter, and a fixed error
/// <c>statusCode</c> for failure propagation tests.
/// </summary>
file sealed class FakeHandler : HttpMessageHandler
{
    private readonly Dictionary<string, string> _responses;
    private readonly Dictionary<string, string>? _rawContent;
    private readonly Dictionary<string, string>? _page2Responses;
    private readonly HttpStatusCode _statusCode;

    public FakeHandler(
        Dictionary<string, string> responses,
        Dictionary<string, string>? rawContent = null,
        Dictionary<string, string>? page2Responses = null,
        HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        _responses = responses;
        _rawContent = rawContent;
        _page2Responses = page2Responses;
        _statusCode = statusCode;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();

        // Check raw file content first (for content readability tests)
        if (_rawContent is not null)
        {
            var rawKey = _rawContent.Keys.FirstOrDefault(k => url.Contains(k,
                StringComparison.Ordinal));
            if (rawKey is not null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_rawContent[rawKey], Encoding.UTF8,
                        "application/octet-stream")
                });
        }

        // Check page 2 responses when URL contains page=2
        if (_page2Responses is not null && url.Contains("page=2", StringComparison.Ordinal))
        {
            var p2Key = _page2Responses.Keys.FirstOrDefault(k => url.Contains(k,
                StringComparison.Ordinal));
            if (p2Key is not null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_page2Responses[p2Key], Encoding.UTF8,
                        "application/json")
                });
        }

        // Return fixed error status code when configured
        if (_statusCode != HttpStatusCode.OK)
            return Task.FromResult(new HttpResponseMessage(_statusCode));

        var key = _responses.Keys.FirstOrDefault(k => url.Contains(k,
            StringComparison.Ordinal));
        if (key is null)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(_responses[key], Encoding.UTF8, "application/json")
        });
    }
}
