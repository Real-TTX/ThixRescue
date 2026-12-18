using System.Net;
using System.Text;
using ThixRescue.Core.Business;

namespace ThixRescue.Tests;

/// <summary>
/// The rolling release of a channel puts every build under the same address: an update whose manifest an earlier check read downloads the
/// build of now instead of failing with "Prüfsumme stimmt nicht" until the next check.
/// </summary>
public sealed class UpdateChannelTests
{
    [Fact]
    public async Task An_update_found_hours_ago_downloads_the_build_the_channel_holds_now()
    {
        var channel = new Channel(Manifest(7, "0.1.7"));
        using var _ = UpdateService.UseHttpHandlerForTests(channel);

        var fresh = await UpdateService.FreshManifestAsync(Manifest(5, "0.1.5"), CancellationToken.None);

        Assert.Equal(7, fresh.BuildNumber);
        Assert.Equal("0.1.7", fresh.Version);
        Assert.EndsWith("/release-channel/" + UpdateService.ManifestFileName, Assert.Single(channel.Requests));
    }

    [Fact]
    public async Task The_same_build_another_channel_or_an_unreadable_manifest_keep_the_update_that_was_found()
    {
        var found = Manifest(7, "0.1.7");

        using (UpdateService.UseHttpHandlerForTests(new Channel(Manifest(7, "0.1.7"))))
        {
            Assert.Same(found, await UpdateService.FreshManifestAsync(found, CancellationToken.None));
            Assert.Null(await UpdateService.NewerManifestAsync(found, CancellationToken.None)); // a damaged download stays damaged
        }

        using (UpdateService.UseHttpHandlerForTests(new Channel(Manifest(9, "0.1.9", channel: "nightly"))))
        {
            Assert.Same(found, await UpdateService.FreshManifestAsync(found, CancellationToken.None));
        }

        using (UpdateService.UseHttpHandlerForTests(new Channel(null)))
        {
            Assert.Same(found, await UpdateService.FreshManifestAsync(found, CancellationToken.None));
        }
    }

    private static UpdateManifest Manifest(int buildNumber, string version, string channel = "release")
    {
        var win = new { file = $"Setup-{buildNumber}.exe", sha256 = new string('a', 64) };
        var zip = new { file = $"App-{buildNumber}.zip", sha256 = new string('b', 64) };
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            version,
            channel,
            buildNumber,
            setup = win.file,
            sha256 = win.sha256,
            publishedAt = "2026-12-12T10:00:00Z",
            packages = new Dictionary<string, object>
            {
                ["win-x64"] = win, ["win-arm64"] = win, ["osx-arm64"] = zip, ["osx-x64"] = zip, ["linux-x64"] = zip, ["linux-arm64"] = zip,
            },
        });
        return System.Text.Json.JsonSerializer.Deserialize<UpdateManifest>(json)!;
    }

    /// <summary>The release of a channel: answers its manifest (500 when there is none).</summary>
    private sealed class Channel(UpdateManifest? manifest) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request.RequestUri!.ToString());
            }

            return Task.FromResult(manifest is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(manifest), Encoding.UTF8, "application/json"),
                });
        }
    }
}
