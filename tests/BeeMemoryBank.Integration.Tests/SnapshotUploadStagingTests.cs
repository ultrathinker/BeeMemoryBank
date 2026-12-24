using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.IO;
using BeeMemoryBank.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// An uploaded snapshot is the vault in a file: while it is received and checked it stays in the node's own working folder (owner-only, swept at
/// the next start), never in the system's temporary folder.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class SnapshotUploadStagingTests
{
    // ASP.NET keeps a file of a form it reads in the system's temporary folder: the upload must not be read as a form.
    private sealed class FormSpy : IStartupFilter
    {
        public bool ReadAsForm { get; private set; }
        public string PathToWatch { get; init; } = "/api/snapshots/upload";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                await rest();
                if (context.Request.Path == PathToWatch) ReadAsForm = context.Features.Get<IFormFeature>()?.Form is not null;
            });
            next(app);
        };
    }

    [Fact]
    public async Task An_uploaded_snapshot_is_received_into_the_working_folder_of_the_node()
    {
        var spy = new FormSpy();
        using var factory = new BmbWebApplicationFactory { TestServices = services => services.AddSingleton<IStartupFilter>(spy) };
        using var client = factory.CreateClient();
        await factory.InitializeEncryptedNodeAsync(password: "uploadStagingPassword");
        var created = await client.PostAsync("/api/snapshots", null);
        created.EnsureSuccessStatusCode();
        var fileName = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
        var snapshots = factory.Services.GetRequiredService<SnapshotService>();
        var bytes = await File.ReadAllBytesAsync(snapshots.GetSnapshotPath(fileName));
        string? working = null;
        snapshots.UploadWorkingFile = path => working = path;

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
        form.Add(file, "file", "uploaded.tar.gz");
        var response = await client.PostAsync("/api/snapshots/upload", form);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        spy.ReadAsForm.Should().BeFalse("a form is buffered in the system's temporary folder");
        Path.GetDirectoryName(working).Should().Be(SnapshotStaging.DirIn(factory.DataPath));
        var saved = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
        (await File.ReadAllBytesAsync(Path.Combine(snapshots.SnapshotsDir, saved))).Should().Equal(bytes);
        Directory.EnumerateFileSystemEntries(SnapshotStaging.DirIn(factory.DataPath)).Should().BeEmpty("nothing is left behind");
    }

    /// <summary>A scanner or an indexer looking at a file that was just written keeps Windows from moving it, for a moment.</summary>
    [WindowsOnlyFact]
    public async Task An_uploaded_snapshot_is_kept_though_another_program_has_the_received_file_open_for_a_moment()
    {
        using var factory = new BmbWebApplicationFactory();
        using var client = factory.CreateClient();
        await factory.InitializeEncryptedNodeAsync(password: "uploadStagingPassword");
        var created = await client.PostAsync("/api/snapshots", null);
        created.EnsureSuccessStatusCode();
        var fileName = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
        var snapshots = factory.Services.GetRequiredService<SnapshotService>();
        var bytes = await File.ReadAllBytesAsync(snapshots.GetSnapshotPath(fileName));
        var released = Task.CompletedTask;
        snapshots.UploadWorkingFile = path =>
        {
            // Read, and no sharing of delete: what such a program commonly asks for.
            var looking = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            released = Task.Run(async () =>
            {
                await Task.Delay(250);
                await looking.DisposeAsync();
            });
        };

        var saved = await snapshots.SaveUploadedAsync(new MemoryStream(bytes));
        await released;

        (await File.ReadAllBytesAsync(Path.Combine(snapshots.SnapshotsDir, saved.FileName))).Should().Equal(bytes);
        Directory.EnumerateFileSystemEntries(SnapshotStaging.DirIn(factory.DataPath)).Should().BeEmpty("nothing is left behind");
    }

    [Fact]
    public async Task An_upload_with_no_file_in_it_is_refused_and_leaves_nothing()
    {
        using var factory = new BmbWebApplicationFactory();
        using var client = factory.CreateClient();
        await factory.InitializeEncryptedNodeAsync(password: "uploadStagingPassword");
        using var noFile = new MultipartFormDataContent { { new StringContent("text"), "note" } };
        using var emptyFile = new MultipartFormDataContent { { new ByteArrayContent([]), "file", "empty.tar.gz" } };

        (await client.PostAsync("/api/snapshots/upload", noFile)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync("/api/snapshots/upload", emptyFile)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync("/api/snapshots/upload", new StringContent("not a form"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var staging = SnapshotStaging.DirIn(factory.DataPath);
        (Directory.Exists(staging) ? Directory.EnumerateFileSystemEntries(staging) : []).Should().BeEmpty();
    }

    [Fact]
    public async Task An_upload_through_the_web_page_streams_without_reading_a_form_on_web_or_api()
    {
        var apiSpy = new FormSpy { PathToWatch = "/api/snapshots/upload" };
        var webSpy = new FormSpy { PathToWatch = "/Admin/Snapshots" };
        using var apiFactory = new BmbWebApplicationFactory { TestServices = services => services.AddSingleton<IStartupFilter>(apiSpy) };
        using var apiClient = apiFactory.CreateClient();
        await apiFactory.InitializeEncryptedNodeAsync(password: "uploadStagingPassword");
        var created = await apiClient.PostAsync("/api/snapshots", null);
        created.EnsureSuccessStatusCode();
        var fileName = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
        var snapshots = apiFactory.Services.GetRequiredService<SnapshotService>();
        var bytes = await File.ReadAllBytesAsync(snapshots.GetSnapshotPath(fileName));

        using var webFactory = new BmbWebHostFactory { TestServices = s => s.AddSingleton<IStartupFilter>(webSpy) };
        webFactory.RouteOutboundHttpThrough(apiFactory.Server.CreateHandler());
        using var admin = await WebLogin.LoginAsync(webFactory, "admin", "uploadStagingPassword");

        var pageResp = await admin.GetAsync("/Admin/Snapshots");
        var html = await pageResp.Content.ReadAsStringAsync();
        var tokenMatch = System.Text.RegularExpressions.Regex.Match(html, "__RequestVerificationToken[^>]*value=\"([^\"]+)\"");
        tokenMatch.Success.Should().BeTrue();
        var cookies = new List<string>();
        if (admin.DefaultRequestHeaders.TryGetValues("Cookie", out var sessionCookies)) cookies.AddRange(sessionCookies);
        if (pageResp.Headers.TryGetValues("Set-Cookie", out var setCookies)) cookies.AddRange(setCookies.Select(c => c.Split(';')[0]));

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
        form.Add(file, "file", "uploaded-web.tar.gz");
        using var post = new HttpRequestMessage(HttpMethod.Post, "/Admin/Snapshots?handler=UploadSnapshot") { Content = form };
        post.Headers.Add("RequestVerificationToken", tokenMatch.Groups[1].Value);
        if (cookies.Count > 0) post.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));

        var response = await admin.SendAsync(post);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        webSpy.ReadAsForm.Should().BeFalse("the Web host must stream the snapshot instead of buffering a form in OS temp");
        apiSpy.ReadAsForm.Should().BeFalse("the API host must stream the snapshot instead of buffering a form in OS temp");
        Directory.EnumerateFileSystemEntries(SnapshotStaging.DirIn(apiFactory.DataPath)).Should().BeEmpty("nothing is left behind");
    }

    [Fact]
    public async Task An_upload_through_the_web_page_without_antiforgery_token_is_refused_and_writes_nothing()
    {
        var webSpy = new FormSpy { PathToWatch = "/Admin/Snapshots" };
        using var apiFactory = new BmbWebApplicationFactory();
        using var apiClient = apiFactory.CreateClient();
        await apiFactory.InitializeEncryptedNodeAsync(password: "uploadStagingPassword");
        var created = await apiClient.PostAsync("/api/snapshots", null);
        created.EnsureSuccessStatusCode();
        var fileName = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
        var snapshots = apiFactory.Services.GetRequiredService<SnapshotService>();
        var before = Directory.GetFiles(snapshots.SnapshotsDir).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var raw = await File.ReadAllBytesAsync(snapshots.GetSnapshotPath(fileName));
        // Exceed ASP.NET Core's 64 KB multipart memory buffer threshold so reading the form would spill to OS temp.
        var bytes = raw.Length > 128 * 1024 ? raw : [.. raw, .. new byte[128 * 1024 - raw.Length]];

        using var webFactory = new BmbWebHostFactory { TestServices = s => s.AddSingleton<IStartupFilter>(webSpy) };
        webFactory.RouteOutboundHttpThrough(apiFactory.Server.CreateHandler());
        using var admin = await WebLogin.LoginAsync(webFactory, "admin", "uploadStagingPassword");

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
        form.Add(file, "file", "no-token.tar.gz");
        using var post = new HttpRequestMessage(HttpMethod.Post, "/Admin/Snapshots?handler=UploadSnapshot") { Content = form };

        var response = await admin.SendAsync(post);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "missing antiforgery token must be rejected before accepting the upload");
        webSpy.ReadAsForm.Should().BeFalse("missing header token must be rejected before antiforgery reads the multipart form into OS temp");
        Directory.GetFiles(snapshots.SnapshotsDir).OrderBy(f => f, StringComparer.Ordinal).Should().Equal(before);
        var staging = SnapshotStaging.DirIn(apiFactory.DataPath);
        (Directory.Exists(staging) ? Directory.EnumerateFileSystemEntries(staging) : []).Should().BeEmpty();
    }

    [Fact]
    public async Task An_upload_with_repeated_handler_query_parameter_without_token_is_refused_before_reading_form()
    {
        var webSpy = new FormSpy { PathToWatch = "/Admin/Snapshots" };
        using var apiFactory = new BmbWebApplicationFactory();
        using var apiClient = apiFactory.CreateClient();
        await apiFactory.InitializeEncryptedNodeAsync(password: "uploadStagingPassword");
        var created = await apiClient.PostAsync("/api/snapshots", null);
        created.EnsureSuccessStatusCode();
        var fileName = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
        var snapshots = apiFactory.Services.GetRequiredService<SnapshotService>();
        var raw = await File.ReadAllBytesAsync(snapshots.GetSnapshotPath(fileName));
        var bytes = raw.Length > 128 * 1024 ? raw : [.. raw, .. new byte[128 * 1024 - raw.Length]];

        using var webFactory = new BmbWebHostFactory { TestServices = s => s.AddSingleton<IStartupFilter>(webSpy) };
        webFactory.RouteOutboundHttpThrough(apiFactory.Server.CreateHandler());
        using var admin = await WebLogin.LoginAsync(webFactory, "admin", "uploadStagingPassword");

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
        form.Add(file, "file", "dup-handler.tar.gz");
        using var post = new HttpRequestMessage(HttpMethod.Post, "/Admin/Snapshots?handler=UploadSnapshot&handler=x") { Content = form };

        var response = await admin.SendAsync(post);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        webSpy.ReadAsForm.Should().BeFalse("Razor Pages selects the first handler value, so the guard must reject repeated handler parameters before antiforgery reads the form");
    }
}
