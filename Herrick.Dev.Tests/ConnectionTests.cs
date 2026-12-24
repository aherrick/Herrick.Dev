using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.EntityFrameworkCore;

namespace Herrick.Dev.Tests;

/// <summary>What connecting an account saves, and what's left when it's removed.</summary>
public sealed class ConnectionTests : IAsyncDisposable
{
    const string Secret = "x-bearer-token-nobody-should-see";

    readonly TestApp app = new();

    public ConnectionTests()
    {
        Project("1234");
        Credits(20);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    void Project(string id) => app.Providers.Answer("/2/usage/tweets", $$$"""{"data":{"project_id":"{{{id}}}"}}""");

    void Credits(decimal left) => app.Providers.Answer("/2/usage/credits", $$$"""{"data":{"total_balance":{{{left}}}}}""");

    Task<int> Connect(string secret = Secret) => app.Connect("x", new() { Secrets = new() { ["BearerToken"] = secret } });

    Dictionary<string, string> Saved() => app.Get<SettingsFile>().Read(app.Provider("x"));

    [Fact]
    public async Task DisconnectingRemovesTheKeyAndStopsSyncButKeepsHistory()
    {
        var id = await Connect();
        Assert.Equal(Secret, Saved()["BearerToken"]);
        await app.Get<ConnectionService>().Disconnect(id, default);
        Assert.Empty(Saved());
        Assert.DoesNotContain(Secret, File.ReadAllText(app.SettingsPath));

        app.Providers.Requests.Clear();
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(1));
        Assert.Empty(app.Providers.Requests);
        Assert.Equal((true, false), (dashboard.IsEmpty, dashboard.IsNew));
        Assert.Equal(id, Assert.Single(dashboard.Disconnected).Id);
        Assert.Single((await app.Get<DashboardService>().LoadHistory(id)).Balances);
    }

    [Fact]
    public async Task ClearingHistoryRemovesEverythingAboutTheAccount()
    {
        var (id, connections) = (await Connect(), app.Get<ConnectionService>());
        // Only a disconnected account can be cleared.
        await connections.ClearHistory(id, default);
        Assert.Single((await app.Dashboard()).Connections);

        await connections.Disconnect(id, default);
        await connections.ClearHistory(id, default);
        Assert.True((await app.Dashboard()).IsNew);
        await using var db = await app.Get<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        Assert.Equal((0, 0), (await db.Balances.CountAsync(), await db.Set<Snapshot>().CountAsync()));
    }

    [Fact]
    public async Task ConnectingTheSameAccountAgainContinuesItsHistory()
    {
        var id = await Connect();
        await app.Get<ConnectionService>().Disconnect(id, default);
        Credits(15);
        app.Time.Now += TimeSpan.FromHours(1);
        Assert.Equal(id, await Connect("another-token"));
        var dashboard = await app.Dashboard();
        Assert.Equal((1, 0), (dashboard.Connections.Count, dashboard.Disconnected.Count));
        Assert.Equal("$5.00", Assert.Single(dashboard.Total).ToString());
        Assert.Equal("another-token", Saved()["BearerToken"]);
    }

    [Fact]
    public async Task AKeyFromAnotherAccountIsRefusedWhenItsMeantAsAReplacement()
    {
        var (id, connections) = (await Connect(), app.Get<ConnectionService>());
        Project("5678");
        var access = new Access { Secrets = new() { ["BearerToken"] = "another-token" } };
        var account = await connections.Verify(app.Provider("x"), access, default);
        var refusal = await Assert.ThrowsAsync<ProviderException>(() => connections.Reconnect(id, account, access, default));
        Assert.Equal("That belongs to Project 5678, but this connection is for Project 1234. Disconnect this one first to switch.", refusal.Message);
        Assert.Equal(Secret, Saved()["BearerToken"]);
    }

    [Fact]
    public async Task ChoicesSurviveANewKey()
    {
        app.Providers.Answer("api.github.com/user", """{"id":42,"login":"ada"}""");
        app.Providers.Answer("/user/repos", """[{"id":1,"full_name":"ada/site","html_url":"https://github.com/ada/site","archived":false}]""");
        app.Providers.Answer("/actions/runs", """{"workflow_runs":[]}""");
        var id = await app.Connect("github", new() { Secrets = new() { ["Token"] = "github_pat_example" }, Tracked = ["1"] });
        app.FillIn("GitHub", """{"Token":"github_pat_renewed"}""");
        await app.SyncAfter(TimeSpan.FromSeconds(15));
        Assert.Equal(["1"], (await app.Dashboard()).Find(id).Tracked);
    }

    [Fact]
    public async Task ChangingWhatIsTrackedShowsAtOnce()
    {
        app.Providers.Answer("api.github.com/user", """{"id":42,"login":"ada"}""");
        app.Providers.Answer("/user/repos", """
            [{"id":1,"full_name":"ada/site","html_url":"https://github.com/ada/site","archived":false},
             {"id":2,"full_name":"ada/app","html_url":"https://github.com/ada/app","archived":false}]
            """);
        app.Providers.Answer("/actions/runs", """{"workflow_runs":[]}""");
        var (id, connections) = (await app.Connect("github", new() { Secrets = new() { ["Token"] = "github_pat_example" } }), app.Get<ConnectionService>());
        var choices = await connections.Choices((await app.Dashboard()).Find(id), default);
        Assert.Equal(["ada/site", "ada/app"], choices.Select(choice => choice.Name));
        await connections.Track(id, [choices[1].Id], default);
        Assert.Equal(["ada/app"], (await app.Dashboard()).Repos.Select(row => row.Item.Name));
    }
}
