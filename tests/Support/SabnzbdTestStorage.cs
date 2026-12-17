using Microsoft.Data.Sqlite;

namespace Proxyarr.TestSupport;

internal sealed class SabnzbdTestStorage : IDisposable
{
    public string Root { get; } =
        Path.Combine(
            OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
            $"proxyarr-tests-sab-{Guid.NewGuid():N}"
        );

    public string Database => Root + "/state.db";
    public string Source => Root + "/completed";
    public string Staging => Root + "/staging";

    public SabnzbdTestStorage() => Directory.CreateDirectory(Source);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(Root, recursive: true);
    }
}
