using System.Net;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Adapters.ModDb;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbWriteTests : IDisposable
{
    private const string Base = "https://mock.moddb.test";
    private const string Slug = "skyrim-overhaul";
    private const string AddPath = "/mods/skyrim-overhaul/downloads/add";
    private const string FilePath = "/mods/skyrim-overhaul/downloads/skyrim-overhaul-143";
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ExpiredMessage = "ModDB session expired or not signed in; sign in again and update MODDB_FREEMAN_COOKIE";

    private const string Changelog = """
        ## 1.4.3
        - Fixed the weather presets resetting after a save is loaded
        - Faster loading of the lighting tables on large cells
        """;

    // ModDB refuses a news article released everywhere without 2 or more images.
    private const string NewsChangelog = Changelog + """


        ![Weather preset menu](https://example.test/weather.jpg)

        ![Lighting on a large cell](https://example.test/lighting.jpg)
        """;

    private const string HomeSignedIn = """
        <html><body><div id="searchbox"><span class="member"><a href="/members/testmember">TestMember</a></span></div></body></html>
        """;

    private const string HomeSignedOut = """
        <html><body><div id="searchbox"><a href="/members/login">Sign in</a></div></body></html>
        """;

    private const string ModPage = """
        <html><head><title>Skyrim Overhaul mod - ModDB</title><meta property="og:title" content="Skyrim Overhaul" /></head><body><div id="searchbox"><span class="member"><a href="/members/testmember">TestMember</a></span></div></body></html>
        """;

    private const string ChallengePage = "<html><title>Just a moment...</title><div class='cf-challenge'></div></html>";

    private static HttpResponseMessage Challenge() => Html(ChallengePage, HttpStatusCode.Forbidden);

    /// <summary>Asserts a result tells the user to check the given page first and does not suggest posting again by another route.</summary>
    private static void AssertAsksToCheck(string summary, string checkUrl)
    {
        Assert.Contains(checkUrl, summary);
        Assert.Contains("may or may not", summary);
        Assert.Contains("before running again", summary);
        Assert.DoesNotContain("Staging Kit", summary);
        Assert.DoesNotContain("via your browser", summary);
        Assert.DoesNotContain("Nothing was", summary);
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("modmcp-moddb-write-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ModDb", name));

    private static string AddForm(string hash) =>
        Fixture("downloads-add.html")
            .Replace("test-mod", Slug, StringComparison.Ordinal)
            .Replace("0123456789abcdef0123456789abcdef", hash, StringComparison.Ordinal);

    /// <summary>ModDB's error page for a form: the form comes back with the error tooltip.</summary>
    private static string ErrorPage(string formName) =>
        Fixture("post-error.html").Replace("downloadsform", formName, StringComparison.Ordinal);

    private static HttpResponseMessage Html(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Redirect(string location)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Found);
        r.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return r;
    }

    private static ModDbOptions Opts() => new()
    {
        BaseUrl = Base,
        MinRequestInterval = TimeSpan.Zero,
        UploadPollInterval = TimeSpan.Zero
    };

    private static CredentialResolver Creds(string? cookie) =>
        new(new Dictionary<string, string?> { [ModDbOptions.SessionCookieEnvVar] = cookie });

    private static ModDbAdapter Adapter(RecordingHttpHandler handler, string? cookie = "test-freeman-cookie") =>
        new(new HttpClient(handler), new ReleaseStager(), Opts(), Creds(cookie), new HttpClient(handler));

    private string Archive()
    {
        var path = Path.Combine(_dir, "skyrim-overhaul-1.4.3.zip");
        File.WriteAllBytes(path, "fake-moddb-archive"u8.ToArray());
        return path;
    }

    private string Preview()
    {
        var path = Path.Combine(_dir, "preview.png");
        File.WriteAllBytes(path, TestImages.Png(1024, 768));
        return path;
    }

    private PublishReleaseRequest Request(Action<PublishReleaseRequestBuilder>? tweak = null)
    {
        var b = new PublishReleaseRequestBuilder
        {
            ArchivePath = Archive(),
            PreviewImagePath = Preview(),
            ChangelogMarkdown = Changelog,
            StagingOutputDir = Path.Combine(_dir, "staging")
        };
        tweak?.Invoke(b);
        return new PublishReleaseRequest
        {
            Site = "moddb",
            Target = new ModTarget { Site = "moddb", ModSlug = Slug },
            Version = "1.4.3",
            ArchivePath = b.ArchivePath,
            ArchiveUrl = b.ArchiveUrl,
            PreviewImagePath = b.PreviewImagePath,
            FileDisplayName = b.FileDisplayName,
            FileDescription = b.FileDescription,
            Category = b.Category,
            ChangelogMarkdown = b.ChangelogMarkdown,
            StagingOutputDir = b.StagingOutputDir
        };
    }

    private sealed class PublishReleaseRequestBuilder
    {
        public string ArchivePath { get; set; } = "";
        public string? ArchiveUrl { get; set; }
        public string? PreviewImagePath { get; set; }
        public string? FileDisplayName { get; set; }
        public string? FileDescription { get; set; }
        public string Category { get; set; } = "main";
        public string? ChangelogMarkdown { get; set; }
        public string? StagingOutputDir { get; set; }
    }

    private sealed record Part(string Name, string? FileName, string? Value);

    private static List<Part> Parts(HttpRequestMessage req)
    {
        var parts = new List<Part>();
        if (req.Content is not MultipartFormDataContent multipart)
        {
            return parts;
        }

        foreach (var part in multipart)
        {
            var cd = part.Headers.ContentDisposition!;
            var name = cd.Name!.Trim('"');
            var fileName = cd.FileName?.Trim('"');
            var value = fileName is null ? part.ReadAsStringAsync().GetAwaiter().GetResult() : null;
            parts.Add(new Part(name, fileName, value));
        }

        return parts;
    }

    /// <summary>A fake ModDB: signed-in home, mod page, add form with the given hashes in turn, upload host and file page.</summary>
    private sealed class FakeModDb
    {
        private readonly Queue<string> _hashes;
        private readonly string _lastHash;
        public Func<HttpRequestMessage, HttpResponseMessage>? FormPost { get; set; }
        public Func<HttpResponseMessage>? Upload { get; set; }
        public Func<HttpResponseMessage>? FilePage { get; set; }
        public string AddPage { get; set; } = "";
        public string Home { get; set; } = HomeSignedIn;
        public List<List<Part>> FormPosts { get; } = [];
        public List<string?> FormPostBodies { get; } = [];
        public List<string> UploadUrls { get; } = [];
        public List<string?> UploadBodies { get; } = [];
        public List<bool> UploadHadCookie { get; } = [];
        public List<bool> FormPostHadCookie { get; } = [];
        public RecordingHttpHandler Handler { get; }

        public FakeModDb(params string[] hashes)
        {
            _hashes = new Queue<string>(hashes.Length == 0 ? [HashA] : hashes);
            _lastHash = _hashes.Last();
            Handler = new RecordingHttpHandler(Respond);
        }

        private HttpResponseMessage Respond(HttpRequestMessage req, string? body)
        {
            var url = req.RequestUri!;
            if (url.Host == "upload.moddb.com")
            {
                if (req.Method == HttpMethod.Post)
                {
                    UploadUrls.Add(url.ToString());
                    UploadBodies.Add(body);
                    UploadHadCookie.Add(req.Headers.Contains("Cookie"));
                    if (Upload is not null)
                    {
                        return Upload();
                    }

                    return body is not null && body.StartsWith("wget=t", StringComparison.Ordinal)
                        ? Json("""{"success":true,"wget":{"name":"skyrim-overhaul-1.4.3.zip","size_bytes":"18","pid":"77","date":"1765400000","hash":"ffee"}}""")
                        : Json("""{"success":true}""");
                }

                return Json("""{"done":1}""");
            }

            Assert.Equal("mock.moddb.test", url.Host);
            switch (req.Method.Method, url.AbsolutePath)
            {
                case ("GET", "/"):
                    return Html(Home);
                case ("GET", "/mods/skyrim-overhaul"):
                    return Html(ModPage);
                case ("GET", AddPath):
                    if (AddPage.Length > 0)
                    {
                        return Html(AddPage);
                    }

                    return Html(AddForm(_hashes.Count > 0 ? _hashes.Dequeue() : _lastHash));
                case ("POST", AddPath):
                    FormPosts.Add(Parts(req));
                    FormPostBodies.Add(body);
                    FormPostHadCookie.Add(req.Headers.Contains("Cookie"));
                    return FormPost?.Invoke(req) ?? Redirect(FilePath);
                case ("GET", FilePath):
                    return FilePage?.Invoke() ?? Html(Fixture("post-success.html"));
                default:
                    throw new InvalidOperationException($"Unexpected request {req.Method} {url}");
            }
        }
    }

    private static string Value(List<Part> parts, string name) =>
        Assert.Single(parts, p => p.Name == name).Value!;

    [Fact]
    public async Task Publish_DryRun_ReadsFormOnly_ReportsPlannedFields()
    {
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.True(res.DryRun);
        Assert.Equal("dry_run", res.Mode);
        Assert.Equal(
            [
                ("GET", $"{Base}/"),
                ("GET", $"{Base}/mods/skyrim-overhaul"),
                ("GET", $"{Base}{AddPath}")
            ],
            fake.Handler.Calls.Select(c => (c.Method.Method, c.Url)).ToList());

        var steps = string.Join("\n", res.PlannedSteps);
        Assert.Contains("upload.moddb.com", steps);
        Assert.Contains("Skyrim Overhaul 1.4.3", steps);
        Assert.Contains("category 2", steps);
        Assert.Null(res.StagedKit);
    }

    [Fact]
    public async Task Publish_DryRun_RefusesALinkStartWithNoAddress()
    {
        var fake = new FakeModDb();
        var request = Request() with { ChangelogMarkdown = "Join links are all https://, so they are clickable in chat, and presets no longer reset." };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(request, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("empty link", AllText(res));
    }

    private static string AllText(PublishReleaseResult res) =>
        string.Join("\n", [res.Summary, res.WebUrl ?? "", .. res.PlannedSteps, .. res.Warnings]);

    [Fact]
    public async Task Publish_DryRun_ArchiveUrlWithToken_ShowsOnlySchemeHostAndFileName()
    {
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(
            Request(b => b.ArchiveUrl = "https://cdn.example.test/private/builds/skyrim-overhaul-1.4.3.zip?X-Amz-Credential=AKIDEXAMPLE&X-Amz-Signature=SECRET123"),
            dryRun: true);

        Assert.True(res.Success, res.Summary);
        var text = AllText(res);
        Assert.DoesNotContain("SECRET123", text);
        Assert.DoesNotContain("AKIDEXAMPLE", text);
        Assert.DoesNotContain("/private/builds", text);
        Assert.Contains(res.PlannedSteps, s => s.Contains("https://cdn.example.test/", StringComparison.Ordinal)
                                              && s.Contains("skyrim-overhaul-1.4.3.zip", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ftp://cdn.example.test/builds/skyrim-overhaul-1.4.3.zip?token=SECRET123")]
    [InlineData("cdn.example.test/builds/skyrim-overhaul-1.4.3.zip?token=SECRET123")]
    public async Task Publish_DryRun_BadArchiveUrl_DoesNotEchoTheUrl(string url)
    {
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.ArchiveUrl = url), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("archive_url", res.Summary);
        Assert.DoesNotContain("SECRET123", AllText(res));
    }

    [Fact]
    public async Task Publish_DryRun_PlannedStepsShowTheSummaryAndDescriptionText()
    {
        var longChangelog = Changelog + "\n" + string.Join("\n", Enumerable.Range(0, 60).Select(i => $"- Fixed weather problem number {i} on large cells"));
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.ChangelogMarkdown = longChangelog), dryRun: true);

        Assert.True(res.Success, res.Summary);
        var summary = ModDbHtml.PlainText(longChangelog, 1000);
        var description = ModDbHtml.FromMarkdown(longChangelog);
        Assert.Contains(res.PlannedSteps, s => s.Contains(summary, StringComparison.Ordinal));
        Assert.Contains(res.PlannedSteps, s => s.Contains(description[..300], StringComparison.Ordinal));
        Assert.DoesNotContain(res.PlannedSteps, s => s.Contains(description, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Publish_DryRun_SummaryTooShort_Fails()
    {
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(
            Request(b =>
            {
                b.FileDescription = "Too short.";
                b.ChangelogMarkdown = "- Tiny fix";
            }),
            dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("summary", res.Summary);
        Assert.Contains("file description", res.Summary);
        Assert.Contains("changelog", res.Summary);
        Assert.Contains("50 to 1000", res.Summary);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Publish_DryRun_ShortDescription_FallsBackToChangelog()
    {
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.FileDescription = "Great mod"), dryRun: true);

        Assert.True(res.Success, res.Summary);
        var plain = ModDbHtml.PlainText(Changelog, 1000);
        Assert.Contains(res.PlannedSteps, s => s.Contains($"a {plain.Length}-character summary", StringComparison.Ordinal));
        Assert.Contains(res.Warnings, w => w.Contains("changelog", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Publish_Live_ShortDescription_PostsChangelogSummary()
    {
        var fake = new FakeModDb(HashA);
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.FileDescription = "Great mod"), dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.Equal(ModDbHtml.PlainText(Changelog, 1000), Value(Assert.Single(fake.FormPosts), "summary"));
    }

    [Fact]
    public async Task Publish_DryRun_DescriptionThatFits_IsUsedAsSummary()
    {
        var description = new string('x', 60);
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.FileDescription = description), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Contains(res.PlannedSteps, s => s.Contains("a 60-character summary", StringComparison.Ordinal));
        Assert.Empty(res.Warnings);
    }

    [Fact]
    public async Task Publish_DryRun_MissingPreviewImage_FailsNamingBothSources()
    {
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.PreviewImagePath = "  "), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("preview_image_path", res.Summary);
        Assert.Contains("previewImage", res.Summary);
        Assert.Contains("targets.moddb", res.Summary);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Publish_DryRun_PreviewImageNotOnDisk_Fails()
    {
        var fake = new FakeModDb();
        var missing = Path.Combine(_dir, "missing.png");
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.PreviewImagePath = missing), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains(missing, res.Summary);
        Assert.Contains("does not exist", res.Summary);
    }

    [Fact]
    public async Task Publish_DryRun_PreviewImageWrongType_FailsListingAllowedTypes()
    {
        var fake = new FakeModDb();
        var bmp = Path.Combine(_dir, "preview.bmp");
        File.WriteAllBytes(bmp, [1, 2, 3]);
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.PreviewImagePath = bmp), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("preview.bmp", res.Summary);
        Assert.Contains("gif, jpg, jpeg, png", res.Summary);
    }

    [Fact]
    public async Task Publish_DryRun_BlankArchiveUrl_UsesLocalFile()
    {
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.ArchiveUrl = "  "), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Contains(res.PlannedSteps, s => s.StartsWith("Upload 'skyrim-overhaul-1.4.3.zip'", StringComparison.Ordinal));
        Assert.NotNull(res.ArchiveSha256);
    }

    [Fact]
    public async Task Publish_Live_UploadRejected_FailsWithoutPostingForm()
    {
        var fake = new FakeModDb(HashA) { Upload = () => Json("""{"error":true,"text":"File type not allowed"}""") };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.Equal("live_web", res.Mode);
        Assert.Contains("File type not allowed", res.Summary);
        Assert.Single(fake.UploadUrls);
        Assert.Empty(fake.FormPosts);
    }

    [Fact]
    public async Task Publish_DryRun_UnknownCategory_ListsFormOptions()
    {
        var fake = new FakeModDb();
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.Category = "soundtrack"), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("soundtrack", res.Summary);
        Assert.Contains("2 Full Version", res.Summary);
        Assert.Contains("24 Other", res.Summary);
    }

    [Fact]
    public async Task Publish_Live_LocalFile_UploadsThenPostsForm()
    {
        var fake = new FakeModDb(HashA);
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.False(res.DryRun);
        Assert.Equal("live_web", res.Mode);
        Assert.Equal("skyrim-overhaul-143", res.ModFileId);
        Assert.Equal($"{Base}{FilePath}", res.WebUrl);

        var order = fake.Handler.Calls
            .Where(c => c.Url.Contains("/downloads/", StringComparison.Ordinal))
            .Select(c => (c.Method.Method, c.Url))
            .ToList();
        Assert.Equal(
            [
                ("GET", $"{Base}{AddPath}"),
                ("POST", $"https://upload.moddb.com/downloads/ajax/upload/{HashA}"),
                ("POST", $"{Base}{AddPath}"),
                ("GET", $"{Base}{FilePath}")
            ],
            order);

        Assert.Equal([false], fake.UploadHadCookie);
        Assert.Equal([true], fake.FormPostHadCookie);

        var parts = Assert.Single(fake.FormPosts);
        Assert.DoesNotContain(parts, p => p.Name == "filedata");
        Assert.Equal("skyrim-overhaul-1.4.3.zip", Value(parts, "filedataUp"));
        Assert.Equal(HashA, Value(parts, "formhash"));
        var logo = Assert.Single(parts, p => p.Name == "logo");
        Assert.Equal("preview.png", logo.FileName);
        Assert.Equal("Skyrim Overhaul 1.4.3", Value(parts, "name"));
        Assert.Equal("2", Value(parts, "category"));
        Assert.Equal("0", Value(parts, "datechoose"));
        Assert.Equal("0", Value(parts, "legacy"));
        Assert.Equal("1", Value(parts, "platformstemp"));
        Assert.Equal("Submit", Value(parts, "downloads"));
        Assert.Equal(
            ModDbHtml.PlainText(Changelog, 1000),
            Value(parts, "summary"));
        Assert.Equal(ModDbHtml.FromMarkdown(Changelog), Value(parts, "description"));
        Assert.Equal(["Some Mod (Some Game)|mods100"], parts.Where(p => p.Name == "links[]").Select(p => p.Value).ToList());

        // Part headers look like a browser's: quoted names, plain filename, no filename*.
        var raw = Assert.Single(fake.FormPostBodies)!;
        Assert.Contains("Content-Disposition: form-data; name=\"links[]\"", raw);
        Assert.Contains("Content-Disposition: form-data; name=\"logo\"; filename=\"preview.png\"", raw);
        Assert.DoesNotContain("filename*", raw);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publish_Live_ArchiveUrl_UsesWget(bool withLocalPath)
    {
        var fake = new FakeModDb(HashA);
        var res = await Adapter(fake.Handler).PublishReleaseAsync(
            Request(b =>
            {
                b.ArchivePath = withLocalPath ? Path.Combine(_dir, "not-built-here.zip") : string.Empty;
                b.ArchiveUrl = "https://cdn.example.test/builds/skyrim-overhaul-1.4.3.zip";
            }),
            dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.Equal("live_web", res.Mode);
        var body = Assert.Single(fake.UploadBodies);
        Assert.StartsWith("wget=t&filedataWget=", body);
        Assert.Contains("cdn.example.test", body);
        Assert.Contains(fake.Handler.Calls, c => c.Url.Contains("/html/scripts/uploadprogress.php", StringComparison.Ordinal));
        var parts = Assert.Single(fake.FormPosts);
        Assert.Equal("skyrim-overhaul-1.4.3.zip", Value(parts, "filedataUp"));
        Assert.DoesNotContain(parts, p => p.Name == "filedata");
    }

    [Fact]
    public async Task Publish_Live_FormErrors_AreReturnedVerbatim()
    {
        var fake = new FakeModDb(HashA) { FormPost = _ => Html(Fixture("post-error.html")) };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.Equal("live_web", res.Mode);
        Assert.Contains("Name is required", res.Warnings);
        Assert.Contains("Summary is too short", res.Warnings);
        Assert.Contains("Name is required", res.Summary);
        Assert.Contains("Nothing was published", res.Summary);
        Assert.Null(res.ModFileId);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(500)]
    public async Task Publish_Live_UnrecognizedResultPage_AsksToCheckBeforeRetrying(int status)
    {
        var fake = new FakeModDb(HashA)
        {
            FormPost = _ => Html("<html><body><p>Thanks for your upload</p></body></html>", (HttpStatusCode)status)
        };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.DoesNotContain("Nothing was published", res.Summary);
        Assert.DoesNotContain("Run again", res.Summary);
        Assert.Contains($"{Base}/mods/skyrim-overhaul/downloads", res.Summary);
        Assert.Contains("before running again", res.Summary);
        Assert.Equal($"{Base}/mods/skyrim-overhaul/downloads", res.WebUrl);
    }

    [Fact]
    public async Task Publish_Live_TooltipWithoutForm_AsksToCheckBeforeRetrying()
    {
        var fake = new FakeModDb(HashA) { FormPost = _ => Html(Fixture("post-tooltip-no-form.html")) };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/skyrim-overhaul/downloads");
    }

    [Fact]
    public async Task Publish_Live_ChallengeAfterPost_AsksToCheckBeforeRetrying()
    {
        // ModDB accepted the post (302 to the new file) and the next GET was challenged.
        var fake = new FakeModDb(HashA) { FilePage = Challenge };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.Single(fake.FormPosts);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/skyrim-overhaul/downloads");
        Assert.Equal($"{Base}/mods/skyrim-overhaul/downloads", res.WebUrl);
    }

    [Fact]
    public async Task Publish_Live_NetworkErrorDuringPost_AsksToCheckBeforeRetrying()
    {
        var fake = new FakeModDb(HashA) { FormPost = _ => throw new HttpRequestException("Connection reset by peer") };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/skyrim-overhaul/downloads");
        Assert.Contains("Connection reset by peer", res.Summary);
    }

    [Fact]
    public async Task Publish_Live_TimeoutDuringPost_AsksToCheckBeforeRetrying()
    {
        var fake = new FakeModDb(HashA) { FormPost = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout") };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/skyrim-overhaul/downloads");
    }

    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Publish_Live_RedirectThatWouldResendTheForm_AsksToCheckBeforeRetrying(int status)
    {
        var fake = new FakeModDb(HashA)
        {
            FormPost = _ =>
            {
                var r = new HttpResponseMessage((HttpStatusCode)status);
                r.Headers.Location = new Uri($"{Base}{AddPath}");
                return r;
            }
        };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.Single(fake.FormPosts);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/skyrim-overhaul/downloads");
    }

    [Fact]
    public async Task Publish_Live_TooManyRedirectsAfterPost_AsksToCheckBeforeRetrying()
    {
        // The post is accepted, then the new file page keeps redirecting to itself.
        var fake = new FakeModDb(HashA) { FormPost = _ => Redirect(FilePath), FilePage = () => Redirect(FilePath) };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/skyrim-overhaul/downloads");
    }

    [Fact]
    public async Task Publish_Live_CallerCancelsDuringPost_Throws()
    {
        using var cts = new CancellationTokenSource();
        var fake = new FakeModDb(HashA)
        {
            FormPost = _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false, cts.Token));
    }

    [Fact]
    public async Task Publish_Live_ChallengeBeforePost_StaysANormalFailure()
    {
        var fake = new FakeModDb(HashA) { Upload = Challenge };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.Empty(fake.FormPosts);
        Assert.DoesNotContain("may or may not", res.Summary);
    }

    [Fact]
    public async Task Publish_Live_RetryFetchesFreshFormHash()
    {
        var posts = 0;
        var fake = new FakeModDb(HashA, HashB);
        fake.FormPost = _ => ++posts == 1 ? Html(Fixture("post-error.html")) : Redirect(FilePath);
        var adapter = Adapter(fake.Handler);

        var first = await adapter.PublishReleaseAsync(Request(), dryRun: false);
        var second = await adapter.PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(first.Success);
        Assert.True(second.Success, second.Summary);
        Assert.Equal(2, fake.Handler.Calls.Count(c => c.Method == HttpMethod.Get && c.Url == $"{Base}{AddPath}"));
        Assert.Equal(
            [
                $"https://upload.moddb.com/downloads/ajax/upload/{HashA}",
                $"https://upload.moddb.com/downloads/ajax/upload/{HashB}"
            ],
            fake.UploadUrls);
        Assert.Equal([HashA, HashB], fake.FormPosts.Select(p => Value(p, "formhash")).ToList());
    }

    [Fact]
    public async Task Publish_ExpiredCookie_StopsBeforeUpload()
    {
        var fake = new FakeModDb { AddPage = Fixture("downloads-add-guest.html") };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.Equal(ExpiredMessage, res.Summary);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
        Assert.Empty(fake.UploadUrls);
    }

    [Fact]
    public async Task Publish_SignedInWithoutPermission_SaysSo()
    {
        var fake = new FakeModDb { AddPage = Fixture("downloads-add-no-permission.html") };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.Equal("Signed in to ModDB as testmember, but this account cannot add files to skyrim-overhaul.", res.Summary);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Publish_SignedOutHome_StopsWithSameMessage()
    {
        var fake = new FakeModDb { Home = HomeSignedOut };
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(), dryRun: false);

        Assert.False(res.Success);
        Assert.Equal(ExpiredMessage, res.Summary);
        Assert.Equal([("GET", $"{Base}/")], fake.Handler.Calls.Select(c => (c.Method.Method, c.Url)).ToList());
    }

    [Fact]
    public async Task Publish_NoCookie_KeepsStagedKit()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP expected without a cookie"));
        var res = await Adapter(handler, cookie: null).PublishReleaseAsync(Request(), dryRun: false);

        Assert.True(res.Success);
        Assert.Equal("staged_kit", res.Mode);
        Assert.NotNull(res.StagedKit);
        Assert.Contains(res.Warnings, w => w.Contains("MODDB_FREEMAN_COOKIE", StringComparison.Ordinal));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Publish_NoCookie_UrlOnly_ExplainsTheKitNeedsAFile()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP expected without a cookie"));
        var res = await Adapter(handler, cookie: null).PublishReleaseAsync(
            Request(b =>
            {
                b.ArchivePath = string.Empty;
                b.ArchiveUrl = "https://cdn.example.test/builds/skyrim-overhaul-1.4.3.zip";
            }),
            dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("archive_path", res.Summary);
        Assert.Contains("MODDB_FREEMAN_COOKIE", res.Summary);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task PrepareReleaseKit_WithCookie_StillOnlyStages()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("prepare_release_kit must not touch ModDB"));
        var res = await Adapter(handler).ExecuteActionAsync(
            "prepare_release_kit",
            JsonSerializer.SerializeToElement(new
            {
                mod_slug = Slug,
                version = "1.4.3",
                archive_path = Archive(),
                output_dir = Path.Combine(_dir, "staging")
            }),
            dryRun: false);

        Assert.True(res.Success);
        Assert.Empty(handler.Calls);
        Assert.Contains("staged_kit", res.Data!.Value.GetRawText());
    }

    [Fact]
    public void Capabilities_DescribeFormBasedWrites()
    {
        var caps = Adapter(new RecordingHttpHandler(_ => throw new InvalidOperationException())).Capabilities;

        Assert.True(caps.CanUploadNewFile);
        Assert.True(caps.CanPushFileVersion);
        Assert.True(caps.CanUpdateChangelog);
        Assert.True(caps.CanEditModMetadata);
        Assert.Equal("ModDB session cookie (freeman)", caps.AuthType);
        Assert.Equal("MODDB_FREEMAN_COOKIE", caps.AuthEnvVar);
        Assert.Equal("html", caps.MarkupFormat);
    }

    // ---- update_mod_page ----

    private const string EditPath = "/mods/skyrim-overhaul/edit";
    private const string NewSummary = "A rewritten summary for the Skyrim Overhaul page that is comfortably long enough.";
    private const string NewDescriptionMarkdown = "# Skyrim Overhaul\n\nNow with **weather** fixes.";

    private static string EditForm(string hash, Func<string, string>? tweak = null)
    {
        var html = Fixture("mods-edit.html")
            .Replace("test-mod", Slug, StringComparison.Ordinal)
            .Replace("0123456789abcdef0123456789abcdef", hash, StringComparison.Ordinal);
        return tweak is null ? html : tweak(html);
    }

    private static ModDbForm ParsedEditForm(string html) =>
        ModDbForm.Parse(html, new Uri(Base + EditPath), "modsform")!;

    private sealed class FakeEdit
    {
        public string EditPage { get; set; } = EditForm(HashA);
        public string Home { get; set; } = HomeSignedIn;
        public Func<HttpResponseMessage> PostResponse { get; set; } = () => Redirect("/mods/skyrim-overhaul");
        public HttpStatusCode ModPageStatus { get; set; } = HttpStatusCode.OK;
        public string ModPageHtml { get; set; } = ModPage;
        public List<List<Part>> Posts { get; } = [];
        public List<bool> PostHadCookie { get; } = [];
        public RecordingHttpHandler Handler { get; }

        public FakeEdit()
        {
            Handler = new RecordingHttpHandler(req =>
            {
                Assert.Equal("mock.moddb.test", req.RequestUri!.Host);
                switch (req.Method.Method, req.RequestUri.AbsolutePath)
                {
                    case ("GET", "/"):
                        return Html(Home);
                    case ("GET", EditPath):
                        return Html(EditPage);
                    case ("POST", EditPath):
                        Posts.Add(Parts(req));
                        PostHadCookie.Add(req.Headers.Contains("Cookie"));
                        return PostResponse();
                    case ("GET", "/mods/skyrim-overhaul"):
                        return Html(ModPageHtml, ModPageStatus);
                    default:
                        throw new InvalidOperationException($"Unexpected request {req.Method} {req.RequestUri}");
                }
            });
        }
    }

    private string DescriptionFile(string markdown = NewDescriptionMarkdown)
    {
        var path = Path.Combine(_dir, "description.md");
        File.WriteAllText(path, markdown);
        return path;
    }

    private static Task<SiteActionResult> UpdatePage(ModDbAdapter adapter, object parameters, bool dryRun) =>
        adapter.ExecuteActionAsync("update_mod_page", JsonSerializer.SerializeToElement(parameters), dryRun);

    private static string FormSha(SiteActionResult res) =>
        res.Data!.Value.GetProperty("form_sha256").GetString()!;

    [Fact]
    public async Task UpdatePage_DryRun_ReturnsFingerprintAndDiff()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, description_path = DescriptionFile(), summary = NewSummary }, dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.True(res.DryRun);
        Assert.Equal(
            [("GET", $"{Base}/"), ("GET", $"{Base}{EditPath}")],
            fake.Handler.Calls.Select(c => (c.Method.Method, c.Url)).ToList());
        Assert.Equal(ParsedEditForm(EditForm(HashA)).Fingerprint(), FormSha(res));
        Assert.Contains(FormSha(res), res.Summary);

        var changes = res.Data!.Value.GetProperty("changes").EnumerateArray().ToList();
        Assert.Equal(["description", "summary"], changes.Select(c => c.GetProperty("field").GetString()).ToList());
        var description = changes[0];
        Assert.Contains("Hello", description.GetProperty("before").GetString());
        Assert.Contains("weather", description.GetProperty("after").GetString());
        Assert.Equal(NewSummary, changes[1].GetProperty("after").GetString());
        Assert.Contains("A test summary", changes[1].GetProperty("before").GetString());
    }

    [Fact]
    public async Task UpdatePage_DryRun_OnlyReportsFieldsThatChange()
    {
        var fake = new FakeEdit();
        var same = "A test summary that is long enough to pass the minimum length check.";
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, summary = same }, dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Empty(res.Data!.Value.GetProperty("changes").EnumerateArray());
        Assert.Contains("nothing", res.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpdatePage_DryRun_TruncatesLongDescriptionPreviews()
    {
        var fake = new FakeEdit();
        var long_ = string.Join("\n\n", Enumerable.Range(0, 200).Select(i => $"Paragraph number {i} of the page."));
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, description_path = DescriptionFile(long_) }, dryRun: true);

        var change = res.Data!.Value.GetProperty("changes")[0];
        Assert.True(change.GetProperty("after").GetString()!.Length < 1000);
        Assert.True(change.GetProperty("after").GetString()!.Length > 100);
    }

    [Fact]
    public async Task UpdatePage_DryRun_PreviewDoesNotSplitASurrogatePair()
    {
        // "<p>" plus 396 letters puts the emoji's two UTF-16 units at positions 399 and 400, across the 400 cut.
        var markdown = new string('a', 396) + "\U0001F600 and more text after it.";
        Assert.Equal(399, ModDbHtml.FromMarkdown(markdown).IndexOf('\uD83D'));
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, description_path = DescriptionFile(markdown) }, dryRun: true);

        Assert.True(res.Success, res.Summary);
        var after = res.Data!.Value.GetProperty("changes")[0].GetProperty("after").GetString()!;
        // JSON turns a lone surrogate into U+FFFD, so look for that as well.
        Assert.DoesNotContain('\uFFFD', after);
        for (var i = 0; i < after.Length; i++)
        {
            if (char.IsHighSurrogate(after[i]))
            {
                Assert.True(i + 1 < after.Length && char.IsLowSurrogate(after[i + 1]), $"Lone high surrogate at {i}");
            }
            else if (char.IsLowSurrogate(after[i]))
            {
                Assert.True(i > 0 && char.IsHighSurrogate(after[i - 1]), $"Lone low surrogate at {i}");
            }
        }
    }

    [Fact]
    public async Task UpdatePage_DryRun_SummaryTooShort_FailsWithoutPost()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, summary = "Too short." }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("50 to 1000", res.Summary);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task UpdatePage_DryRun_MissingDescriptionFile_FailsWithoutThrowing()
    {
        var fake = new FakeEdit();
        var missing = Path.Combine(_dir, "nope.md");
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, description_path = missing }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains(missing, res.Summary);
    }

    [Fact]
    public async Task UpdatePage_NeitherDescriptionNorSummary_IsRejected()
    {
        var fake = new FakeEdit();
        await Assert.ThrowsAsync<ArgumentException>(() => UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug }, dryRun: true));
        Assert.Empty(fake.Handler.Calls);
    }

    [Fact]
    public async Task UpdatePage_Live_RequiresFingerprint()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, summary = NewSummary }, dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("expected_form_sha256", res.Summary);
        Assert.Contains("dry run", res.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("form_sha256", res.Summary);
        Assert.Empty(fake.Handler.Calls);
    }

    [Fact]
    public async Task UpdatePage_Live_StopsWhenPageChanged()
    {
        var older = ParsedEditForm(EditForm(HashA, h => h.Replace("A test summary that is long", "An older summary that is long", StringComparison.Ordinal))).Fingerprint();
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = older }, dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("changed", res.Summary);
        Assert.Contains("dry run", res.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task UpdatePage_Live_RoundTripsEveryOtherField()
    {
        var fake = new FakeEdit();
        var form = ParsedEditForm(EditForm(HashA));
        var expected = form.Fingerprint().ToUpperInvariant() + " ";
        var description = ModDbHtml.FromMarkdown(NewDescriptionMarkdown);

        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, description_path = DescriptionFile(), summary = NewSummary, expected_form_sha256 = expected },
            dryRun: false);

        Assert.True(res.Success, res.Summary);
        var post = Assert.Single(fake.Posts);
        Assert.True(Assert.Single(fake.PostHadCookie));

        var want = form.RoundTripValues()
            .Select(p => p.Key switch
            {
                "description" => new KeyValuePair<string, string>("description", description),
                "summary" => new KeyValuePair<string, string>("summary", NewSummary),
                _ => p
            })
            .Select(p => (p.Key, p.Value))
            .ToList();
        Assert.Equal(want, post.Select(p => (p.Name, p.Value!)).ToList());

        Assert.Equal(["1", "3"], post.Where(p => p.Name == "links[]").Select(p => p.Value).ToList());
        Assert.Equal("7", Value(post, "game"));
        Assert.Equal(["admin[articles]", "admin[downloads]"], post.Where(p => p.Name.StartsWith("admin[", StringComparison.Ordinal)).Select(p => p.Name).ToList());
        Assert.Equal(HashA, Value(post, "formhash"));
        Assert.Equal("Submit", Value(post, "mods"));
        Assert.DoesNotContain(post, p => p.Name is "icon" or "logo" or "header" || p.FileName is not null);
        Assert.Contains("Updated", res.Summary);
    }

    [Theory]
    [InlineData("<input type=\"text\" name=\"developer\" value=\"\">", "developer")]
    [InlineData("<input type=\"checkbox\" name=\"admin[media]\" value=\"1\">", "admin[media]")]
    [InlineData("<input type=\"submit\" name=\"mods\" value=\"Submit\">", "mods")]
    public async Task UpdatePage_Live_RefusesWhenExpectedFieldMissing(string control, string name)
    {
        var fake = new FakeEdit { EditPage = EditForm(HashA, h => h.Replace(control, "", StringComparison.Ordinal)) };
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = sha }, dryRun: false);

        Assert.False(res.Success);
        Assert.Contains(name, res.Summary);
        Assert.Contains("Nothing was sent", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task UpdatePage_Live_MisNestedMarkup_RefusesInsteadOfDroppingFields()
    {
        // A closing tag that ends the form early in the parser leaves the later controls outside it.
        var fake = new FakeEdit
        {
            EditPage = EditForm(HashA, h => h
                .Replace("<form name=\"modsform\"", "<div class=\"box\"><form name=\"modsform\"", StringComparison.Ordinal)
                .Replace("<input type=\"text\" name=\"tags\"", "</div><input type=\"text\" name=\"tags\"", StringComparison.Ordinal))
        };
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = sha }, dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("tags", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task UpdatePage_DryRun_ListsTheRoundTripFieldNames()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, summary = NewSummary }, dryRun: true);

        Assert.True(res.Success, res.Summary);
        var names = res.Data!.Value.GetProperty("round_trip_fields").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(
            [
                "formhash", "tbd", "year", "month", "day", "genre", "theme", "players", "game", "gamenamer", "developer",
                "developernamer", "homepage", "tags", "nameid", "name", "summary", "description", "links[]", "links[]",
                "admin[articles]", "admin[downloads]", "mods"
            ],
            names);
        Assert.DoesNotContain(res.Data!.Value.GetRawText(), "multiplayer, rpg");
    }

    // ---- update_mod_page: header and icon ----

    private string Header(string name = "header.png", byte[]? bytes = null) =>
        TestImages.Write(_dir, name, bytes ?? TestImages.Png(1900, 300));

    /// <summary>The edit form with ids on its image inputs and the given validateFile lines, as the add form has them.</summary>
    private static string EditFormWithImageLimits(string hash, string script) =>
        EditForm(hash, h => h
            .Replace("<input type=\"file\" name=\"icon\">", "<input type=\"file\" name=\"icon\" id=\"modsicon\">", StringComparison.Ordinal)
            .Replace("<input type=\"file\" name=\"header\">", "<input type=\"file\" name=\"header\" id=\"modsheader\">", StringComparison.Ordinal)
            .Replace("</script>", script + "\n</script>", StringComparison.Ordinal));

    [Fact]
    public async Task UpdatePage_DryRun_HeaderOnly_ReportsTheImageAndSendsNothing()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, header_path = Header() }, dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Empty(fake.Posts);
        Assert.Contains("header image", res.Summary);
        Assert.Contains(FormSha(res), res.Summary);
        Assert.Empty(res.Warnings);
        Assert.Empty(res.Data!.Value.GetProperty("changes").EnumerateArray());
        var image = Assert.Single(res.Data!.Value.GetProperty("images").EnumerateArray().ToList());
        Assert.Equal("header", image.GetProperty("field").GetString());
        Assert.Equal("header.png", image.GetProperty("file").GetString());
        Assert.Equal("png", image.GetProperty("format").GetString());
        Assert.Equal(1900, image.GetProperty("width").GetInt32());
        Assert.Equal(300, image.GetProperty("height").GetInt32());
        Assert.Equal(1024 * 1024, image.GetProperty("max_bytes").GetInt64());
        Assert.StartsWith("add-mod form", image.GetProperty("limits_from").GetString());
    }

    [Fact]
    public async Task UpdatePage_DryRun_UsesTheEditFormsOwnLimitsWhenItStatesThem()
    {
        var fake = new FakeEdit
        {
            EditPage = EditFormWithImageLimits(HashA, "$(\"#modsheader\").validateFile(2048, \"gif|jpg|jpeg|png\");")
        };
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, header_path = Header() }, dryRun: true);

        Assert.True(res.Success, res.Summary);
        var image = res.Data!.Value.GetProperty("images")[0];
        Assert.Equal(2048 * 1024, image.GetProperty("max_bytes").GetInt64());
        Assert.Equal("edit form", image.GetProperty("limits_from").GetString());
    }

    [Fact]
    public async Task UpdatePage_DryRun_ImageOverTheFormsLimits_IsRefused()
    {
        var fake = new FakeEdit
        {
            EditPage = EditFormWithImageLimits(HashA, "$(\"#modsicon\").validateFile(1, \"gif\");")
        };
        var icon = TestImages.Write(_dir, "icon.png", [.. TestImages.Png(256, 256), .. new byte[2048]]);
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, icon_path = icon }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("at most 1,024 bytes", res.Summary);
        Assert.Contains("Allowed: gif", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Theory]
    [InlineData("header.png")]
    [InlineData("header.jpg")]
    public async Task UpdatePage_DryRun_WebPUnderAnImageName_IsRefused(string name)
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, header_path = Header(name, TestImages.WebP()) }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("Nothing was sent", res.Summary);
        Assert.Contains("WebP", res.Summary);
        Assert.Contains(name, res.Summary);
        Assert.Contains("gif, jpg and png", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task UpdatePage_DryRun_OddHeaderShapeAndSmallIcon_WarnButPass()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler),
            new
            {
                mod_slug = Slug,
                header_path = Header("header.jpg", TestImages.Jpeg(1280, 720)),
                icon_path = TestImages.Write(_dir, "icon.gif", TestImages.Gif(32, 32))
            },
            dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Contains(res.Warnings, w => w.Contains("1280x720", StringComparison.Ordinal) && w.Contains("950x150", StringComparison.Ordinal));
        Assert.Contains(res.Warnings, w => w.Contains("32x32", StringComparison.Ordinal) && w.Contains("64x64", StringComparison.Ordinal));
        Assert.Contains("header image", res.Summary);
        Assert.Contains("icon", res.Summary);
    }

    [Fact]
    public async Task UpdatePage_DryRun_FormWithoutTheFileField_IsRefused()
    {
        var fake = new FakeEdit
        {
            EditPage = EditForm(HashA, h => h.Replace("<input type=\"file\" name=\"header\">", "", StringComparison.Ordinal))
        };
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, header_path = Header() }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("no 'header' file field", res.Summary);
    }

    [Fact]
    public async Task UpdatePage_Live_Header_PostsTheFileAndEveryOtherFieldUnchanged()
    {
        var fake = new FakeEdit();
        var form = ParsedEditForm(EditForm(HashA));
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, header_path = Header(), expected_form_sha256 = form.Fingerprint() }, dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.Contains("header image", res.Summary);
        var post = Assert.Single(fake.Posts);
        Assert.Equal(
            form.RoundTripValues().Select(p => (p.Key, p.Value)).ToList(),
            post.Where(p => p.FileName is null).Select(p => (p.Name, p.Value!)).ToList());
        var file = Assert.Single(post, p => p.FileName is not null);
        Assert.Equal(("header", "header.png"), (file.Name, file.FileName));
    }

    [Fact]
    public async Task UpdatePage_Live_HeaderWithoutFingerprint_IsRefused()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, header_path = Header() }, dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("expected_form_sha256", res.Summary);
        Assert.Empty(fake.Handler.Calls);
    }

    [Fact]
    public async Task UpdatePage_Live_HeaderWithStaleFingerprint_IsRefused()
    {
        var older = ParsedEditForm(EditForm(HashA, h => h.Replace("multiplayer, rpg", "multiplayer", StringComparison.Ordinal))).Fingerprint();
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, header_path = Header(), expected_form_sha256 = older }, dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("changed since the dry run", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task UpdatePage_Live_ImageSwappedForWebPAfterTheDryRun_IsRefused()
    {
        // The fingerprint covers the form, not the file, so the live run checks the image again.
        var fake = new FakeEdit();
        var path = Header();
        var dry = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, header_path = path }, dryRun: true);
        File.WriteAllBytes(path, TestImages.WebP());
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, header_path = path, expected_form_sha256 = FormSha(dry) }, dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("WebP", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task UpdatePage_Live_UnrecognizedAnswerToAnImageUpload_AsksToCheckThePage()
    {
        // Reading the form back cannot show which header the page has, so the result stays unconfirmed.
        var fake = new FakeEdit { PostResponse = () => Html(EditForm(HashB)) };
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, header_path = Header(), expected_form_sha256 = sha }, dryRun: false);

        Assert.False(res.Success);
        Assert.Single(fake.Posts);
        Assert.Contains($"{Base}/mods/{Slug}", res.Summary);
        Assert.Contains("before running again", res.Summary);
        Assert.Equal(1, fake.Handler.Calls.Count(c => c.Method == HttpMethod.Get && c.Url.EndsWith(EditPath, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Publish_DryRun_PreviewImageThatIsWebP_IsRefused()
    {
        var fake = new FakeModDb();
        var path = TestImages.Write(_dir, "release-shot.png", TestImages.WebP());
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.PreviewImagePath = path), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("WebP", res.Summary);
        Assert.Empty(fake.FormPosts);
    }

    [Fact]
    public async Task Changelog_DryRun_PreviewImageThatIsWebP_IsRefused()
    {
        var fake = new FakeNews();
        var path = TestImages.Write(_dir, "news.jpg", TestImages.WebP());
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(preview: path), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("WebP", res.Summary);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Publish_Live_LabelsThePreviewByItsContentNotItsName()
    {
        var fake = new FakeModDb();
        var path = TestImages.Write(_dir, "preview.jpg", TestImages.Png(1024, 768));
        var res = await Adapter(fake.Handler).PublishReleaseAsync(Request(b => b.PreviewImagePath = path), dryRun: false);

        Assert.True(res.Success, res.Summary);
        var raw = Assert.Single(fake.FormPostBodies)!;
        var logoPart = Assert.Single(raw.Split("--"), p => p.Contains("name=\"logo\"", StringComparison.Ordinal));
        Assert.Contains("filename=\"preview.jpg\"", logoPart);
        Assert.Contains("Content-Type: image/png", logoPart);
    }

    [Fact]
    public async Task UpdatePage_Live_FormErrors_SayNothingChanged()
    {
        var fake = new FakeEdit { PostResponse = () => Html(ErrorPage("modsform")) };
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = sha }, dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("Nothing was changed", res.Summary);
        Assert.NotEmpty(res.Warnings);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(500)]
    public async Task UpdatePage_Live_UnrecognizedResultPage_AsksToCheckThePage(int status)
    {
        var fake = new FakeEdit { PostResponse = () => Html(EditForm(HashB), (HttpStatusCode)status) };
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = sha }, dryRun: false);

        Assert.False(res.Success);
        Assert.DoesNotContain("Nothing was changed", res.Summary);
        Assert.Contains($"{Base}/mods/{Slug}", res.Summary);
        Assert.Contains("before running again", res.Summary);
    }

    [Fact]
    public async Task UpdatePage_Live_ChallengeAfterPost_AsksToCheckThePage()
    {
        var fake = new FakeEdit { ModPageHtml = ChallengePage, ModPageStatus = HttpStatusCode.Forbidden };
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = sha }, dryRun: false);

        Assert.False(res.Success);
        Assert.Single(fake.Posts);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/{Slug}");
    }

    [Fact]
    public async Task UpdatePage_Live_NetworkErrorDuringPost_AsksToCheckThePage()
    {
        var fake = new FakeEdit { PostResponse = () => throw new HttpRequestException("Connection reset by peer") };
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = sha }, dryRun: false);

        Assert.False(res.Success);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/{Slug}");
    }

    [Fact]
    public async Task UpdatePage_NoCookie_FailsNamingTheVariableWithoutHttp()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler, cookie: null),
            new { mod_slug = Slug, summary = NewSummary }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("MODDB_FREEMAN_COOKIE", res.Summary);
        Assert.Empty(fake.Handler.Calls);
    }

    [Fact]
    public async Task UpdatePage_ExpiredCookie_StopsWithTheSessionMessage()
    {
        var fake = new FakeEdit { Home = HomeSignedOut };
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, summary = NewSummary }, dryRun: true);

        Assert.False(res.Success);
        Assert.Equal(ExpiredMessage, res.Summary);
    }

    [Fact]
    public async Task UpdatePage_DryRun_HtmlInTheDescriptionFile_IsRefused()
    {
        var fake = new FakeEdit();
        var html = "<h2>Skyrim Overhaul</h2>\n<p>Now with <strong>weather</strong> fixes.</p>";
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, description_path = DescriptionFile(html) }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("<h2>", res.Summary + string.Join(" ", res.Warnings));
        Assert.Contains("Markdown", res.Summary + string.Join(" ", res.Warnings));
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task UpdatePage_DryRun_HtmlInsideCode_IsAllowed()
    {
        var fake = new FakeEdit();
        var md = "Use `<br>` for a line break.\n\n```html\n<p>Example</p>\n```";
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, description_path = DescriptionFile(md) }, dryRun: true);

        Assert.True(res.Success, res.Summary);
    }

    [Fact]
    public async Task UpdatePage_DryRun_ReportsATextDiffOfTheDescription()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler), new { mod_slug = Slug, description_path = DescriptionFile() }, dryRun: true);

        Assert.True(res.Success, res.Summary);
        var diff = res.Data!.Value.GetProperty("description_diff");
        Assert.False(diff.GetProperty("equivalent").GetBoolean());
        var lines = diff.GetProperty("lines").EnumerateArray().Select(l => l.GetString()!).ToList();
        Assert.Contains(lines, l => l.StartsWith("+ ", StringComparison.Ordinal) && l.Contains("weather", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("- ", StringComparison.Ordinal) && l.Contains("Hello", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains('<'));
    }

    [Fact]
    public async Task UpdatePage_Live_UnrecognizedAnswerButSavedForm_CountsAsSaved()
    {
        var fake = new FakeEdit();
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        // ModDB answers with a page the parser does not know, and the edit form read back holds the new summary.
        fake.PostResponse = () =>
        {
            fake.EditPage = EditForm(HashB, h => h.Replace("A test summary that is long enough to pass the minimum length check.", NewSummary, StringComparison.Ordinal));
            return Html(fake.EditPage);
        };
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = sha }, dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.Single(fake.Posts);
        Assert.Contains(res.Warnings, w => w.Contains("read back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdatePage_Live_UnrecognizedAnswerAndOnlyTheLinkDiffers_IsNotCountedAsSaved()
    {
        // The new description changes only a link target; the form read back still has the old one.
        var oldHtml = "<p>Get it <a href=\"https://old.test/file\">here</a>.</p>";
        var fake = new FakeEdit { EditPage = EditForm(HashA, h => SetDescription(h, oldHtml)) };
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        fake.PostResponse = () => Html(fake.EditPage);
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, description_path = DescriptionFile("Get it [here](https://new.test/file)."), expected_form_sha256 = sha },
            dryRun: false);

        Assert.False(res.Success);
        Assert.Single(fake.Posts);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/{Slug}");
    }

    private static string SetDescription(string formHtml, string description)
    {
        var start = formHtml.IndexOf("<textarea name=\"description\"", StringComparison.Ordinal);
        var open = formHtml.IndexOf('>', start) + 1;
        var close = formHtml.IndexOf("</textarea>", open, StringComparison.Ordinal);
        return formHtml[..open] + System.Net.WebUtility.HtmlEncode(description) + formHtml[close..];
    }

    [Fact]
    public async Task UpdatePage_Live_UnrecognizedAnswerAndReadBackFails_AsksToCheck()
    {
        var fake = new FakeEdit();
        var sha = ParsedEditForm(fake.EditPage).Fingerprint();
        fake.PostResponse = () =>
        {
            fake.EditPage = ChallengePage;
            return Html("<html><body>Something else</body></html>");
        };
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, summary = NewSummary, expected_form_sha256 = sha }, dryRun: false);

        Assert.False(res.Success);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/{Slug}");
    }

    [Fact]
    public void SiteActions_ListUpdateModPage()
    {
        var action = Assert.Single(
            Adapter(new RecordingHttpHandler(_ => throw new InvalidOperationException())).SiteActions,
            a => a.Name == "update_mod_page");
        Assert.True(action.IsMutating);
        Assert.True(action.SupportsDryRun);
        Assert.Contains(action.Parameters, p => p.Name == "mod_slug" && p.Required);
        Assert.Contains(action.Parameters, p => p.Name == "expected_form_sha256");
    }

    // ---- update_changelog as a news article ----

    private const string NewsAddPath = "/mods/skyrim-overhaul/articles/add";
    private const string NewsPath = "/mods/skyrim-overhaul/news/skyrim-overhaul-143-released";
    private const string NewsDonePage = """
        <html><body><div id="searchbox"><span class="member"><a href="/members/testmember">TestMember</a></span></div>
        <div class="content"><h2>Skyrim Overhaul 1.4.3</h2></div></body></html>
        """;

    private static string NewsForm(string hash) =>
        Fixture("articles-add.html")
            .Replace("test-mod", Slug, StringComparison.Ordinal)
            .Replace("0123456789abcdef0123456789abcdef", hash, StringComparison.Ordinal);

    private sealed class FakeNews
    {
        private readonly Queue<string> _hashes;
        public string Home { get; set; } = HomeSignedIn;
        public string? FormPage { get; set; }
        public Func<HttpResponseMessage> PostResponse { get; set; } = () => Redirect(NewsPath);
        public string DonePage { get; set; } = NewsDonePage;
        public HttpStatusCode DoneStatus { get; set; } = HttpStatusCode.OK;
        public List<List<Part>> Posts { get; } = [];
        public List<bool> PostHadCookie { get; } = [];
        public RecordingHttpHandler Handler { get; }

        public FakeNews(params string[] hashes)
        {
            _hashes = new Queue<string>(hashes.Length == 0 ? [HashA] : hashes);
            Handler = new RecordingHttpHandler(req =>
            {
                Assert.Equal("mock.moddb.test", req.RequestUri!.Host);
                switch (req.Method.Method, req.RequestUri.AbsolutePath)
                {
                    case ("GET", "/"):
                        return Html(Home);
                    case ("GET", "/mods/skyrim-overhaul"):
                        return Html(ModPage);
                    case ("GET", NewsAddPath):
                        return Html(FormPage ?? NewsForm(_hashes.Count > 1 ? _hashes.Dequeue() : _hashes.Peek()));
                    case ("POST", NewsAddPath):
                        Posts.Add(Parts(req));
                        PostHadCookie.Add(req.Headers.Contains("Cookie"));
                        return PostResponse();
                    case ("GET", NewsPath):
                        return Html(DonePage, DoneStatus);
                    default:
                        throw new InvalidOperationException($"Unexpected request {req.Method} {req.RequestUri}");
                }
            });
        }
    }

    private UpdateChangelogRequest ChangelogRequest(string? changelog = NewsChangelog, string? preview = "default", string version = "1.4.3") => new()
    {
        Site = "moddb",
        Target = new ModTarget { Site = "moddb", ModSlug = Slug },
        Version = version,
        ChangelogMarkdown = changelog!,
        PreviewImagePath = preview == "default" ? Preview() : preview,
        StagingOutputDir = Path.Combine(_dir, "staging")
    };

    [Fact]
    public async Task Changelog_DryRun_ReadsFormOnly_ReportsPlan()
    {
        var fake = new FakeNews();
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Equal("dry_run", res.Mode);
        Assert.Equal(
            [("GET", $"{Base}/"), ("GET", $"{Base}/mods/skyrim-overhaul"), ("GET", $"{Base}{NewsAddPath}")],
            fake.Handler.Calls.Select(c => (c.Method.Method, c.Url)).ToList());
        var steps = string.Join("\n", res.PlannedSteps);
        Assert.Contains("Skyrim Overhaul 1.4.3", steps);
        Assert.Contains("News", steps);
        Assert.Null(res.StagedKit);
    }

    [Fact]
    public async Task Changelog_DryRun_PlannedStepsShowTheSummaryAndDescriptionText()
    {
        var fake = new FakeNews();
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Contains(res.PlannedSteps, s => s.Contains(ModDbHtml.PlainText(NewsChangelog, 500), StringComparison.Ordinal));
        Assert.Contains(res.PlannedSteps, s => s.Contains(ModDbHtml.FromMarkdown(NewsChangelog), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Changelog_DryRun_ValidatesSummaryLength()
    {
        var fake = new FakeNews();
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest("- Tiny fix"), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("50 to 500", res.Summary + string.Join(" ", res.Warnings));
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);

        // A long changelog is cut to fit the summary instead of failing.
        var long_ = string.Join("\n\n", Enumerable.Range(0, 80).Select(i => $"Fixed problem number {i} in the weather system."));
        var ok = await Adapter(new FakeNews().Handler).UpdateChangelogAsync(ChangelogRequest(long_) with { Release = "linked_pages" }, dryRun: true);
        Assert.True(ok.Success, ok.Summary);
    }

    [Fact]
    public async Task Changelog_DryRun_EverywhereWithFewerThanTwoImages_FailsBeforePosting()
    {
        var fake = new FakeNews();
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(Changelog), dryRun: true);

        Assert.False(res.Success);
        var text = res.Summary + " " + string.Join(" ", res.Warnings);
        Assert.Contains("0 images", text);
        Assert.Contains("linked_pages", text);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Changelog_Live_LinkedPages_PostsWithoutImagesAndSetsTheRelease()
    {
        var fake = new FakeNews();
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(Changelog) with { Release = "linked_pages" }, dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.Equal("2", Value(Assert.Single(fake.Posts), "datechoose"));
        Assert.Contains(res.PlannedSteps, s => s.Contains("release on linked pages only", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Changelog_UnknownRelease_IsRefused()
    {
        var fake = new FakeNews();
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest() with { Release = "homepage" }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("everywhere", res.Summary + string.Join(" ", res.Warnings));
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task Changelog_DryRun_MissingPreview_NamesTheParameterOnly()
    {
        var fake = new FakeNews();
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(preview: "  "), dryRun: true);

        Assert.False(res.Success);
        var text = res.Summary + string.Join(" ", res.Warnings);
        Assert.Contains("preview_image_path", text);
        Assert.DoesNotContain("targets.moddb", text);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Changelog_Live_LongName_IsTruncatedAtAWordWithWarning()
    {
        var fake = new FakeNews();
        var version = string.Join(" ", Enumerable.Repeat("release", 20));
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(version: version), dryRun: false);

        Assert.True(res.Success, res.Summary);
        var name = Value(Assert.Single(fake.Posts), "name");
        Assert.True(name.Length <= 100);
        Assert.StartsWith("Skyrim Overhaul release", name);
        Assert.EndsWith("release", name);
        Assert.Contains(res.Warnings, w => w.Contains("shortened", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Changelog_Live_PostsNewsArticle()
    {
        var fake = new FakeNews(HashA);
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.Equal("live_web", res.Mode);
        Assert.Equal("skyrim-overhaul-143-released", res.ResourceId);
        Assert.Equal($"{Base}{NewsPath}", res.WebUrl);
        Assert.Null(res.StagedKit);
        Assert.True(Assert.Single(fake.PostHadCookie));

        var post = Assert.Single(fake.Posts);
        Assert.Equal(HashA, Value(post, "formhash"));
        Assert.Equal("1", Value(post, "type"));
        Assert.Equal("0", Value(post, "datechoose"));
        Assert.Equal("Skyrim Overhaul 1.4.3", Value(post, "name"));
        Assert.Equal(ModDbHtml.PlainText(NewsChangelog, 500), Value(post, "summary"));
        Assert.Equal(ModDbHtml.FromMarkdown(NewsChangelog), Value(post, "description"));
        Assert.Equal("Submit", Value(post, "articles"));
        Assert.Equal("1", Value(post, "platformstemp"));
        Assert.Equal("preview.png", Assert.Single(post, p => p.Name == "logo").FileName);
        Assert.Equal(["Some Mod (Some Game)|mods100"], post.Where(p => p.Name == "links[]").Select(p => p.Value).Where(v => v!.Length > 0).ToList());
    }

    [Fact]
    public async Task Changelog_Live_AwaitingAuthorisation_IsSuccessWithWarning()
    {
        var fake = new FakeNews { DonePage = NewsDonePage.Replace("</body>", "<p>This article is currently awaiting authorisation.</p></body>", StringComparison.Ordinal) };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.Contains(res.Warnings, w => w.Contains("awaiting authorisation", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Changelog_UnsafeMarkdown_IsEscaped()
    {
        var fake = new FakeNews();
        var md = "Fixed a crash on load <script>alert(1)</script> and a few other long-standing weather problems.\n\n<img src=x onerror=alert(2)>";
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(md) with { Release = "linked_pages" }, dryRun: false);

        Assert.True(res.Success, res.Summary);
        var description = Value(Assert.Single(fake.Posts), "description");
        Assert.DoesNotContain("<script", description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", description);
    }

    [Fact]
    public async Task Changelog_Live_FormErrors_SayNothingWasPosted()
    {
        var fake = new FakeNews { PostResponse = () => Html(ErrorPage("articlesform")) };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("Nothing was posted", res.Summary);
        Assert.Contains(res.Warnings, w => w.Contains("Name is required", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(500)]
    public async Task Changelog_Live_UnrecognizedResultPage_AsksToCheckBeforeRetrying(int status)
    {
        var fake = new FakeNews { PostResponse = () => Html(NewsForm(HashB), (HttpStatusCode)status) };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.False(res.Success);
        Assert.DoesNotContain("Nothing was posted", res.Summary);
        Assert.Contains($"{Base}/mods/{Slug}/articles", res.Summary);
        Assert.Contains("before running again", res.Summary);
        Assert.Contains("may or may not", res.Summary);
    }

    [Fact]
    public async Task Changelog_Live_ChallengeAfterPost_AsksToCheckBeforeRetrying()
    {
        var fake = new FakeNews { DonePage = ChallengePage, DoneStatus = HttpStatusCode.Forbidden };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.False(res.Success);
        Assert.Single(fake.Posts);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/{Slug}/articles");
        Assert.Equal($"{Base}/mods/{Slug}/articles", res.WebUrl);
    }

    [Fact]
    public async Task Changelog_Live_NetworkErrorDuringPost_AsksToCheckBeforeRetrying()
    {
        var fake = new FakeNews { PostResponse = () => throw new HttpRequestException("Connection reset by peer") };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.False(res.Success);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/{Slug}/articles");
    }

    [Fact]
    public async Task Changelog_Live_TooltipWithoutForm_AsksToCheckBeforeRetrying()
    {
        var fake = new FakeNews { PostResponse = () => Html(Fixture("post-tooltip-no-form.html")) };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.False(res.Success);
        AssertAsksToCheck(res.Summary, $"{Base}/mods/{Slug}/articles");
    }

    [Fact]
    public async Task Changelog_Live_PermissionNoticePage_IsNotSuccess()
    {
        var fake = new FakeNews { PostResponse = () => Html(Fixture("downloads-add-no-permission.html")) };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("may or may not", res.Summary);
    }

    [Fact]
    public async Task Changelog_ExpiredCookie_StopsWithTheSessionMessage()
    {
        var fake = new FakeNews { Home = HomeSignedOut };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.False(res.Success);
        Assert.Equal(ExpiredMessage, res.Summary);
        Assert.DoesNotContain(fake.Handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Changelog_SignedInWithoutPermission_SaysSo()
    {
        var fake = new FakeNews { FormPage = Fixture("downloads-add-no-permission.html") };
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.False(res.Success);
        Assert.Equal("Signed in to ModDB as testmember, but this account cannot post news on skyrim-overhaul.", res.Summary);
    }

    [Fact]
    public async Task Changelog_NoCookie_KeepsStagedKitWithWarning()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP expected without a cookie"));
        var res = await Adapter(handler, cookie: null).UpdateChangelogAsync(ChangelogRequest(), dryRun: false);

        Assert.True(res.Success);
        Assert.Equal("staged_kit", res.Mode);
        Assert.NotNull(res.StagedKit);
        Assert.Contains(res.Warnings, w => w.Contains("MODDB_FREEMAN_COOKIE", StringComparison.Ordinal));
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("Join links are all https://, so they are clickable in chat, and the weather presets no longer reset.")]
    [InlineData("Join links now start with **https://** and the weather presets no longer reset after a save is loaded.")]
    public async Task Changelog_DryRun_RefusesALinkStartWithNoAddress(string text)
    {
        var fake = new FakeNews();
        var res = await Adapter(fake.Handler).UpdateChangelogAsync(
            ChangelogRequest(text) with { Release = "linked_pages" }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("https://", res.Summary);
        Assert.Contains("empty link", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task UpdatePage_DryRun_RefusesALinkStartWithNoAddress()
    {
        var fake = new FakeEdit();
        var res = await UpdatePage(Adapter(fake.Handler),
            new { mod_slug = Slug, description_path = DescriptionFile("Join links are all https://, so they are clickable.") }, dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("empty link", res.Summary);
    }

    // ---- update_news_article ----

    private const string ArticleSlug = "skyrim-overhaul-143-released";
    private const string ArticleEditPath = NewsPath + "/edit";
    private const string FixedArticle = "Join links now use https, so they are clickable in chat.\n\nThe weather presets no longer reset after a save is loaded.";
    private const string FixedArticleSummary = "Join links now use https, so they are clickable in chat. The weather presets no longer reset after a save is loaded.";

    private static string ArticleForm(Func<string, string>? tweak = null)
    {
        var html = Fixture("articles-edit.html")
            .Replace("test-mod", Slug, StringComparison.Ordinal)
            .Replace("test-article", ArticleSlug, StringComparison.Ordinal)
            .Replace("0123456789abcdef0123456789abcdef", HashA, StringComparison.Ordinal);
        return tweak is null ? html : tweak(html);
    }

    private static ModDbForm ParsedArticleForm(string html) =>
        ModDbForm.Parse(html, new Uri(Base + ArticleEditPath), "articlesform")!;

    private sealed class FakeArticleEdit
    {
        public string EditPage { get; set; } = ArticleForm();
        public string? EditPageAfterPost { get; set; }
        public Func<HttpResponseMessage> PostResponse { get; set; } = () => Redirect(NewsPath);
        public List<List<Part>> Posts { get; } = [];
        public RecordingHttpHandler Handler { get; }

        public FakeArticleEdit()
        {
            Handler = new RecordingHttpHandler(req =>
            {
                Assert.Equal("mock.moddb.test", req.RequestUri!.Host);
                switch (req.Method.Method, req.RequestUri.AbsolutePath.TrimEnd('/'))
                {
                    case ("GET", ""):
                        return Html(HomeSignedIn);
                    case ("GET", ArticleEditPath):
                        return Html(Posts.Count > 0 && EditPageAfterPost is not null ? EditPageAfterPost : EditPage);
                    case ("POST", ArticleEditPath):
                        Posts.Add(Parts(req));
                        return PostResponse();
                    case ("GET", NewsPath):
                        return Html(NewsDonePage);
                    default:
                        throw new InvalidOperationException($"Unexpected request {req.Method} {req.RequestUri}");
                }
            });
        }
    }

    private static Task<SiteActionResult> UpdateArticle(ModDbAdapter adapter, object parameters, bool dryRun) =>
        adapter.ExecuteActionAsync("update_news_article", JsonSerializer.SerializeToElement(parameters), dryRun);

    private object ArticleArgs(string? sha = null, string markdown = FixedArticle, string? summary = null) => new
    {
        mod_slug = Slug, article_slug = ArticleSlug, description_path = DescriptionFile(markdown), summary, expected_form_sha256 = sha
    };

    private static List<string?> ChangedFields(SiteActionResult res) =>
        res.Data!.Value.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("field").GetString()).ToList();

    [Fact]
    public async Task UpdateArticle_DryRun_ShowsTheChangedLineAndRefreshesTheGeneratedSummary()
    {
        var fake = new FakeArticleEdit();
        var res = await UpdateArticle(Adapter(fake.Handler), ArticleArgs(), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Empty(fake.Posts);
        Assert.Equal(ParsedArticleForm(ArticleForm()).Fingerprint(), FormSha(res));
        Assert.Equal(["description", "summary"], ChangedFields(res));
        var diff = res.Data!.Value.GetProperty("description_diff");
        Assert.Equal(1, diff.GetProperty("lines_removed").GetInt32());
        Assert.Equal(1, diff.GetProperty("lines_added").GetInt32());
        Assert.Equal(FixedArticleSummary, res.Data!.Value.GetProperty("changes")[1].GetProperty("after").GetString());
        Assert.Contains("Some Mod 1.4.3", res.Summary);
    }

    [Fact]
    public async Task UpdateArticle_DryRun_KeepsASummaryWrittenByHand()
    {
        var fake = new FakeArticleEdit
        {
            EditPage = ArticleForm(h => h.Replace(">Join links are all https://, so they are clickable in chat. The", ">A short note written by hand on the website. The", StringComparison.Ordinal))
        };
        var res = await UpdateArticle(Adapter(fake.Handler), ArticleArgs(), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Equal(["description"], ChangedFields(res));
    }

    [Fact]
    public async Task UpdateArticle_DryRun_RefusesALinkStartWithNoAddress()
    {
        var fake = new FakeArticleEdit();
        var inText = await UpdateArticle(Adapter(fake.Handler), ArticleArgs(markdown: "Join links are all https://, so they work."), dryRun: true);
        Assert.False(inText.Success);
        Assert.Contains("empty link", inText.Summary);

        var inSummary = await UpdateArticle(Adapter(fake.Handler),
            ArticleArgs(summary: "Join links are all https://, so they are clickable in every chat app."), dryRun: true);
        Assert.False(inSummary.Success);
        Assert.Contains("summary", inSummary.Summary);
        Assert.Contains("empty link", inSummary.Summary);
    }

    [Fact]
    public async Task UpdateArticle_Live_SendsEveryOtherFieldBackAndKeepsTheModLink()
    {
        var fake = new FakeArticleEdit();
        var form = ParsedArticleForm(ArticleForm());
        var res = await UpdateArticle(Adapter(fake.Handler), ArticleArgs(form.Fingerprint()), dryRun: false);

        Assert.True(res.Success, res.Summary);
        var post = Assert.Single(fake.Posts);
        var want = form.RoundTripValues()
            .Select(p => p.Key switch
            {
                "description" => (p.Key, ModDbHtml.FromMarkdown(FixedArticle)),
                "summary" => (p.Key, FixedArticleSummary),
                _ => (p.Key, p.Value)
            })
            .ToList();
        Assert.Equal(want, post.Select(p => (p.Name, p.Value!)).ToList());
        Assert.Equal(["Windows|platforms1", "Some Mod (Some Game)|mods100"], post.Where(p => p.Name == "links[]").Select(p => p.Value).ToList());
        Assert.Equal(ArticleSlug, Value(post, "nameid"));
        Assert.Equal("Save News", Value(post, "articles"));
        Assert.DoesNotContain(post, p => p.Name is "logo" or "preview" || p.FileName is not null);
        Assert.Contains($"{Base}{NewsPath}", res.Summary);
    }

    [Fact]
    public async Task UpdateArticle_Live_RequiresFingerprint()
    {
        var fake = new FakeArticleEdit();
        var res = await UpdateArticle(Adapter(fake.Handler), ArticleArgs(), dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("expected_form_sha256", res.Summary);
        Assert.Empty(fake.Handler.Calls);
    }

    [Fact]
    public async Task UpdateArticle_Live_StopsWhenTheArticleChanged()
    {
        var older = ParsedArticleForm(ArticleForm(h => h.Replace("weather, lighting", "weather", StringComparison.Ordinal))).Fingerprint();
        var fake = new FakeArticleEdit();
        var res = await UpdateArticle(Adapter(fake.Handler), ArticleArgs(older), dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("changed", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Theory]
    [InlineData("name=\"nameid\"", "name=\"renamed\"", "nameid")]
    [InlineData("name=\"platformstemp\"", "name=\"renamed\"", "platformstemp")]
    [InlineData("|mods100\" selected=\"selected\"", "|mods100\"", "linked to a mod")]
    public async Task UpdateArticle_RefusesWhenAFieldOrTheModLinkIsMissing(string from, string to, string said)
    {
        var fake = new FakeArticleEdit { EditPage = ArticleForm(h => h.Replace(from, to, StringComparison.Ordinal)) };
        var res = await UpdateArticle(Adapter(fake.Handler), ArticleArgs(ParsedArticleForm(fake.EditPage).Fingerprint()), dryRun: false);

        Assert.False(res.Success);
        Assert.Contains(said, res.Summary);
        Assert.Contains("Nothing was sent", res.Summary);
        Assert.Empty(fake.Posts);
    }

    [Fact]
    public async Task UpdateArticle_Live_UnrecognizedAnswer_ReadsTheFormBack()
    {
        var sha = ParsedArticleForm(ArticleForm()).Fingerprint();
        var saved = ArticleForm(h => h.Replace("are all https://, so", "now use https, so", StringComparison.Ordinal));
        var fake = new FakeArticleEdit { PostResponse = () => Html("<html><body>Saved?</body></html>"), EditPageAfterPost = saved };
        var res = await UpdateArticle(Adapter(fake.Handler), ArticleArgs(sha), dryRun: false);
        Assert.True(res.Success, res.Summary);
        Assert.Contains(res.Warnings, w => w.Contains("read back", StringComparison.Ordinal));

        var lost = new FakeArticleEdit { PostResponse = () => Html("<html><body>Saved?</body></html>") };
        var unsure = await UpdateArticle(Adapter(lost.Handler), ArticleArgs(sha), dryRun: false);
        Assert.False(unsure.Success);
        AssertAsksToCheck(unsure.Summary, $"{Base}{NewsPath}");
    }

    [Fact]
    public async Task UpdateArticle_NothingToUpdate_IsRejected()
    {
        var fake = new FakeArticleEdit();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            UpdateArticle(Adapter(fake.Handler), new { mod_slug = Slug, article_slug = ArticleSlug }, dryRun: true));
        Assert.Empty(fake.Handler.Calls);
    }
}
