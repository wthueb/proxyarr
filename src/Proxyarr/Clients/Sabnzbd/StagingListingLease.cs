namespace Proxyarr.Clients.Sabnzbd;

internal sealed class StagingListingLease : IDisposable
{
    private readonly List<IDisposable> _locks = [];

    public void Add(IDisposable lease) => _locks.Add(lease);

    public void Dispose()
    {
        foreach (var lease in _locks.AsEnumerable().Reverse())
        {
            lease.Dispose();
        }
    }
}
