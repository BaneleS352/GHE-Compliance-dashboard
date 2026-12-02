namespace Backend.Security;

public interface IUserLookup
{
    Task<CurrentUser?> ResolveByProviderSubjectAsync(
        string providerSubject,
        CancellationToken cancellationToken = default);
}
