namespace Herrick.Dev.Providers;

/// <summary>Asks Windows whether this PC is online, to tell its own lost connection from a provider's outage.</summary>
public class Network
{
    static readonly Guid NetworkListManager = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");

    public virtual bool IsOffline
    {
        get
        {
            dynamic manager = Activator.CreateInstance(Type.GetTypeFromCLSID(NetworkListManager));
            return !manager.IsConnectedToInternet;
        }
    }
}
