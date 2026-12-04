namespace Backend.Security;

public interface IUserLookup
{
    Task<CurrentUser?> ResolveByProviderSubjectAsync(
        string providerSubject,
        CancellationToken cancellationToken = default);

    Task<CurrentUser?> ResolveByLocalAuthIdAsync(
        long userId,
        CancellationToken cancellationToken = default);
}
