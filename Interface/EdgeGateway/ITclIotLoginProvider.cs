using Model.EdgeGateway;

namespace Interface;

public interface ITclIotLoginProvider
{
    Task<TclIotLoginResult> LoginAsync(string userName, string password, CancellationToken cancellationToken);
}
