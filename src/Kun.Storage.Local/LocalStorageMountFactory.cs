using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kun.Storage.Local;

internal sealed class LocalStorageMountFactory(ILoggerFactory? loggers = null) : ISignedStorageMountFactory
{
    public string Kind => "local";

    public ISignedStorageMount Create(string root, Uri endpoint, TimeSpan defaultLifetime, ReadOnlyMemory<byte> signingKey,
        TimeProvider clock, Func<string, bool> acceptUploadKey, Func<string, bool> acceptDownloadKey)
    {
        var options = new LocalFileStorageOptions { RootPath = root, PublicBaseUrl = endpoint, DefaultPresignedUrlLifetime = defaultLifetime };
        var storage = new LocalFileSystemStorage(Options.Create(options), loggers?.CreateLogger<LocalFileSystemStorage>() ?? NullLogger<LocalFileSystemStorage>.Instance, clock);
        return new LocalSignedTransfers(storage, signingKey, clock, acceptUploadKey, acceptDownloadKey);
    }
}
