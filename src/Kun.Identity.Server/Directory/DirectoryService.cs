using Kun.Identity.Abstractions;

namespace Kun.Identity.Server;

internal sealed partial class DirectoryService : IIdentityDirectory
{
    private readonly IdentityAccountContext _context;
    private readonly AccountCredentials _credentials;
    private readonly AccountService _accounts;

    internal DirectoryService(IdentityAccountContext context, AccountCredentials credentials, AccountService accounts)
    {
        _context = context;
        _credentials = credentials;
        _accounts = accounts;
    }
}
