namespace Herrick.Dev.Services;

/// <summary>Knows whether the user is at the dashboard, in any of its tabs, so that a restart can wait until they're gone.</summary>
public sealed class Presence(TimeProvider time)
{
    // Long enough to sign in or get a key somewhere else, and come back to a page that's still as they left it.
    static readonly TimeSpan Break = TimeSpan.FromMinutes(10);

    readonly Lock gate = new();
    readonly HashSet<object> inFront = [];
    DateTimeOffset leftAt;

    /// <summary>They have a tab in front of them, or had one within the last ten minutes.</summary>
    public bool IsHere
    {
        get
        {
            lock (gate)
            {
                return inFront.Count > 0 || time.GetUtcNow() - leftAt < Break;
            }
        }
    }

    /// <summary>A tab came to the front, went to the back or was closed.</summary>
    public void Turn(object tab, bool isHere)
    {
        lock (gate)
        {
            if (isHere)
            {
                inFront.Add(tab);
            }
            else if (inFront.Remove(tab))
            {
                leftAt = time.GetUtcNow();
            }
        }
    }
}
