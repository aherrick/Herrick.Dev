using Herrick.Dev.Services;

namespace Herrick.Dev.Tests;

public sealed class ClonesTests : IDisposable
{
    readonly string code = Directory.CreateTempSubdirectory("herrick-dev-test-").FullName;

    public void Dispose() => Directory.Delete(code, recursive: true);

    void Clone(string folder, string config)
    {
        Directory.CreateDirectory(Path.Combine(code, folder, ".git"));
        File.WriteAllText(Path.Combine(code, folder, ".git", "config"), config);
    }

    string LinkTo(string folder) => new Uri(Path.Combine(code, folder)).AbsoluteUri.Replace("file:///", "vscode://file/");

    [Fact]
    public void AClonesAddressTellsWhichRepositoryItIs()
    {
        Clone("My site", "[core]\n\tbare = false\n[remote \"origin\"]\n\turl = https://github.com/ada/site.git\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n");
        Clone("app", "[remote \"origin\"]\r\n\turl = git@github.com:ada/my.app.git\r\n");
        Clone("fork", "[remote \"upstream\"]\n\turl = https://github.com/grace/tool\n[remote \"origin\"]\n\turl = https://github.com/ada/tool\n");
        Clone("elsewhere", "[remote \"origin\"]\n\turl = https://gitlab.com/ada/other.git\n");
        Clone("local", "[core]\n\tbare = false\n");
        Directory.CreateDirectory(Path.Combine(code, "notes"));

        var links = new Clones("vscode", Path.Combine(code, "missing"), code).Links();
        Assert.Equal(["ada/my.app", "ada/site", "ada/tool"], links.Keys.Order());
        Assert.Equal((LinkTo("My site"), LinkTo("app"), LinkTo("fork")), (links["ada/site"], links["ada/my.app"], links["Ada/Tool"]));
        Assert.EndsWith("/My%20site", links["ada/site"]);
    }

    [Fact]
    public void WithoutVsCodeThereAreNoLinks()
    {
        Clone("site", "[remote \"origin\"]\n\turl = https://github.com/ada/site.git\n");
        Assert.Empty(new Clones(null, code).Links());
    }
}
