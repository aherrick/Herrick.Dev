using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Herrick.Dev.Services;

/// <summary>Finds the user's clones of their repositories, to open them in VS Code.</summary>
/// <param name="editor">What links to VS Code start with, or null when it isn't on this PC.</param>
/// <param name="places">Folders that have a folder for each clone. They don't need to exist.</param>
public sealed partial class Clones(string editor, params string[] places)
{
    /// <summary>Those in the folders where most people keep their code.</summary>
    public static Clones OnThisPc()
    {
        string[] names = ["code", "src", "source", "repos", "git", "dev", "projects", @"source\repos", @"Documents\GitHub"];
        string[] roots =
        [
            .. DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed).Select(drive => drive.Name),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        ];
        // The Insiders edition has links of its own.
        var editor = Array.Find(["vscode", "vscode-insiders"], name =>
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"{name}\shell\open\command");
            return key is not null;
        });
        return new(editor, [.. roots.SelectMany(root => names.Select(name => Path.Combine(root, name)))]);
    }

    /// <summary>The link that opens each one, by the name of its repository on GitHub, such as "ada/site".</summary>
    public Dictionary<string, string> Links()
    {
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (editor is null)
        {
            return links;
        }
        foreach (var folder in places.Where(Directory.Exists).SelectMany(Directory.GetDirectories))
        {
            var config = Path.Combine(folder, ".git", "config");
            if (File.Exists(config) && Origin().Match(File.ReadAllText(config)) is { Success: true } origin)
            {
                links.TryAdd(origin.Groups[1].Value, new Uri(folder).AbsoluteUri.Replace("file:///", $"{editor}://file/"));
            }
        }
        return links;
    }

    [GeneratedRegex("""\[remote "origin"\][^\[]*?url\s*=\s*\S*github\.com[:/](\S+?)(\.git)?\s""", RegexOptions.IgnoreCase)]
    private static partial Regex Origin();
}
