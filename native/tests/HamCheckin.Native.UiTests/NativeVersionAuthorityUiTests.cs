using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using HamCheckin.Native.App.Views;
using HamCheckin.Native.Core.Updates;
using Xunit;

namespace HamCheckin.Native.UiTests;

public sealed class NativeVersionAuthorityUiTests
{
    [Fact]
    public async Task ProjectVersionMatchesAppMetadataAndUpdateUserAgent()
    {
        var sourceDirectory = Path.Combine(AppContext.BaseDirectory, "VersionAuthority");
        var appProject = XDocument.Load(Path.Combine(sourceDirectory, "HamCheckin.Native.App.csproj"));
        var projectVersionText = appProject.Descendants("Version").Single().Value;
        var projectVersion = Version.Parse(projectVersionText);
        Assert.True(projectVersion.Build >= 0);
        var appAssembly = typeof(AboutWindow).Assembly;
        var assemblyVersion = appAssembly.GetName().Version!;
        var fileVersion = Version.Parse(FileVersionInfo.GetVersionInfo(appAssembly.Location).FileVersion!);

        Assert.Equal(projectVersionText, NativeVersion.Current);
        Assert.Equal(projectVersion.Major, assemblyVersion.Major);
        Assert.Equal(projectVersion.Minor, assemblyVersion.Minor);
        Assert.Equal(projectVersion.Build, assemblyVersion.Build);
        Assert.Equal(projectVersion.Revision < 0 ? 0 : projectVersion.Revision, assemblyVersion.Revision);
        Assert.Equal(assemblyVersion, fileVersion);

        XNamespace assemblyNamespace = "urn:schemas-microsoft-com:asm.v1";
        var generatedManifest = XDocument.Load(Path.Combine(sourceDirectory, "app.manifest"));
        var manifestVersionText = generatedManifest.Root?
            .Element(assemblyNamespace + "assemblyIdentity")?
            .Attribute("version")?.Value;
        Assert.NotNull(manifestVersionText);
        var manifestVersion = Version.Parse(manifestVersionText!);
        Assert.True(manifestVersion.Revision >= 0);
        Assert.Equal(assemblyVersion, manifestVersion);
        Assert.False(Version.TryParse("1.0.20-preview.1", out _));
        Assert.False(Version.TryParse("not-a-version", out _));

        var releaseManifest = JsonSerializer.Serialize(new
        {
            version = projectVersionText,
            tag_name = $"v{projectVersionText}",
            download_url = $"https://github.com/HX-Wrdzgzs/ham-checkin-assistant/releases/download/v{projectVersionText}/HAM.exe",
            sha256 = new string('a', 64),
            release_notes = string.Empty
        });
        var handler = new NativeVersionProbeHandler(releaseManifest);
        using var client = new HttpClient(handler);
        var service = new NativeUpdateService(client);

        Assert.Null(await service.CheckAsync());
        Assert.Equal(2, handler.UserAgents.Count);
        Assert.All(handler.UserAgents, userAgent =>
            Assert.Equal($"ham-checkin-assistant/{projectVersionText}", userAgent));
    }

    private sealed class NativeVersionProbeHandler(string releaseManifest) : HttpMessageHandler
    {
        public List<string> UserAgents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UserAgents.Add(request.Headers.UserAgent.ToString());
            var response = request.RequestUri!.AbsoluteUri switch
            {
                NativeVersion.StableApiUrl => new HttpResponseMessage(HttpStatusCode.Forbidden),
                NativeVersion.StableManifestUrl => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseManifest, Encoding.UTF8, "application/json")
                },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
            return Task.FromResult(response);
        }
    }
}
