using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>The X API's prepaid credits. X reports only what's left, so what was used comes from how it falls.</summary>
public sealed class X(Api api) : Provider
{
    public override string Id => "x";

    public override string Name => "X";

    public override string Shows => "API credits left, and how fast posting uses them";

    public override Step[] Steps =>
    [
        new("Open the X Developer Console with the X account your app belongs to. If it asks you to join the Developer Program, you're there with another account.",
            "Open the Developer Console", "https://console.x.com"),
        new("Open your app, or create one, and find its keys and tokens."),
        new("Copy its Bearer token, which can read but can't post. If the app uses one already, enter that one, as generating another turns it off.")
    ];

    public override string Charges => "X's price list has no charge for reading your balance.";

    public override Field[] Fields => [new("BearerToken", "Bearer token") { IsSecret = true }];

    public override Source[] Sources =>
    [
        new(Source.Balance, "balance", Section.Spending, TimeSpan.FromHours(1), "a Bearer token from an app in your project", Balance)
    ];

    // Its button to buy credits is here. The page for them has the account's number in its address, which X's API doesn't give.
    public override string ManageUrl => "https://console.x.com";

    public override string Rejected => "X rejected the saved token.";

    public override string Replace => "Update token";

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var usage = await api.Get("https://api.x.com/2/usage/tweets?usage.fields=project_id", access.Secrets["BearerToken"], ct);
        var project = (string)usage["data"]["project_id"];
        return new(project, $"Project {project}", []);
    }

    async Task<SourceData> Balance(Access access, CancellationToken ct)
    {
        var credits = await api.Get("https://api.x.com/2/usage/credits", access.Secrets["BearerToken"], ct);
        return new() { Balance = new((decimal)credits["data"]["total_balance"], "USD") };
    }
}
