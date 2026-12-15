using System.Net;

namespace Waypoint.Tests;

public class ModRepositoryDownloadTests
{
    const string Index = "https://raw.githubusercontent.com/LocalExile/LocalExile-Mods/main/mods.json";
    const string Releases = "https://api.github.com/repos/LocalExile/LocalExile-Mods/releases?per_page=100";
    const string ZoomIndex = """{"version":1,"mods":[{"id":"zoom","path":"mods/zoom"}]}""";

    sealed class GitHub(Func<string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop) =>
            Task.FromResult(reply(request.RequestUri!.AbsoluteUri));
    }

    static HttpResponseMessage Repository(string owner, string name) => Page(
        $$"""{"id":1449354012,"private":false,"full_name":"{{owner}}/{{name}}","owner":{"id":349515513,"login":"{{owner}}"} }""");

    static string Release(string id, string version, string? count)
    {
        string field = count is null ? "" : ",\"download_count\":" + count;
        return $$"""
        {"tag_name":"{{id}}-v{{version}}","assets":[
            {"name":"{{id}}-{{version}}.zip.sha256","browser_download_url":"checksum","download_count":500},
            {"name":"{{id}}-{{version}}.zip","browser_download_url":"zip"{{field}}}]}
        """;
    }

    static HttpResponseMessage Page(string json, bool more = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        if (more) response.Headers.Add("Link", "<https://example.invalid/untrusted>; rel=\"next\"");
        return response;
    }

    [Theory]
    [InlineData("LocalExile", "LocalExile-Mods")]
    [InlineData("community", "custom-mods")]
    public async Task Totals_use_only_package_assets_from_the_selected_repository_across_all_pages(string owner, string name)
    {
        string newest = Release("zoom", "1.2.0", "3200000000");
        string older = Release("zoom", "1.1.0", "7");
        string zero = Release("other-mod", "1.0.0", "0");
        string releases = $"https://api.github.com/repos/{owner}/{name}/releases?per_page=100";
        var pages = new Dictionary<string, HttpResponseMessage>
        {
            [$"https://api.github.com/repos/{owner}/{name}"] = Repository(owner, name),
            [$"https://raw.githubusercontent.com/{owner}/{name}/main/mods.json"] = Page(ZoomIndex),
            [releases] = Page($"[{older},{zero}]", more: true),
            [releases + "&page=2"] = Page($"[{newest},{older}]"),
        };
        using var client = new HttpClient(new GitHub(url => pages[url]));
        var view = await ModRepository.ReadAsync(client, new ModSource(owner, name));
        Assert.True(view.HistoryComplete);
        Assert.Equal(3_200_000_007L, view.TotalDownloads("zoom"));
        Assert.Equal(0L, view.TotalDownloads("other-mod"));
        Assert.Null(view.TotalDownloads("source-only"));
        Assert.Equal(new long?[] { 3_200_000_000L, 7L }, view.History["zoom"].Select(r => r.DownloadCount));
        Assert.Equal("zoom-v1.2.0", view.Releases["zoom"].Tag);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"20\"")]
    public void Unknown_counts_leave_the_release_installable_and_suppress_its_mod_total(string? count)
    {
        var history = ModRepository.ParseHistory("[" + Release("zoom", "1.1.0", count) + "," + Release("zoom", "1.0.0", "2") + "]");
        var view = new ModRepositoryView(ModSource.Official, [], history, DateTimeOffset.Now);
        Assert.Null(view.Releases["zoom"].DownloadCount);
        Assert.Equal(2, view.History["zoom"].Count);
        Assert.Null(view.TotalDownloads("zoom"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unavailable_page_preserves_the_index_and_any_fetched_releases(bool readFirstPage)
    {
        string release = Release("zoom", "1.1.0", "20");
        using var client = new HttpClient(new GitHub(url => url switch
        {
            "https://api.github.com/repos/LocalExile/LocalExile-Mods" => Repository("LocalExile","LocalExile-Mods"),
            Index => Page(ZoomIndex),
            Releases when readFirstPage => Page($"[{release}]", more: true),
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden),
        }));
        var view = await ModRepository.ReadAsync(client, ModSource.Official);
        Assert.Equal("zoom", Assert.Single(view.Mods).Id);
        Assert.False(view.HistoryComplete);
        Assert.Null(view.TotalDownloads("zoom"));
        Assert.Equal(readFirstPage, view.ReleasesError is null);
        if (readFirstPage) Assert.Equal(20L, view.Releases["zoom"].DownloadCount);
        else Assert.Empty(view.Releases);
    }
}
