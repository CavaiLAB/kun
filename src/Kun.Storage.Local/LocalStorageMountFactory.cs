using Kun.Storage.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kun.Storage.Local;

internal sealed class LocalStorageMountFactory(ILoggerFactory? loggers = null) : ILocalStorageMountFactory
{
    public ILocalStorageMount Create(LocalMountOptions options)
    {
        var storageOptions = new LocalFileStorageOptions { RootPath = options.Root, PublicBaseUrl = options.Endpoint, DefaultPresignedUrlLifetime = options.DefaultLifetime };
        var storage = new LocalFileSystemStorage(Options.Create(storageOptions), loggers?.CreateLogger<LocalFileSystemStorage>() ?? NullLogger<LocalFileSystemStorage>.Instance, options.Clock);
        var transfers = new LocalSignedTransfers(storage, options.SigningKey, options.Clock, options.AcceptUploadKey, options.AcceptDownloadKey);
        return new Mount(storage, transfers, options.Endpoint);
    }

    private sealed class Mount(LocalFileSystemStorage storage, LocalSignedTransfers transfers, Uri endpoint) : ILocalStorageMount
    {
        public ValueTask<PresignedUploadUrl> CreateUploadAsync(string objectKey, string contentType, long maxBytes, TimeSpan lifetime, CancellationToken cancellationToken) =>
            transfers.CreateUploadAsync(endpoint, objectKey, contentType, maxBytes, lifetime, cancellationToken);

        public ValueTask<PresignedDownloadUrl> CreateDownloadAsync(string objectKey, string fileName, TimeSpan lifetime, CancellationToken cancellationToken) =>
            transfers.CreateDownloadAsync(endpoint, objectKey, fileName, lifetime, cancellationToken);

        public IFileStorage Storage => storage;

        public async ValueTask<LocalMountResult> ReceiveAsync(LocalMountRequest request, Stream content, CancellationToken cancellationToken)
        {
            var result = await transfers.ReceiveAsync(new LocalTransferRequest(request.ObjectKey, request.Query, request.Headers), content, cancellationToken).ConfigureAwait(false);
            return result switch
            {
                LocalTransferWriteResult.Stored => LocalMountResult.Stored,
                LocalTransferWriteResult.Rejected => LocalMountResult.Rejected,
                LocalTransferWriteResult.Conflict => LocalMountResult.Conflict,
                LocalTransferWriteResult.TooLarge => LocalMountResult.TooLarge,
                _ => throw new InvalidOperationException("未识别的本地传输结果。")
            };
        }

        public async ValueTask<LocalMountDownload?> OpenAsync(LocalMountRequest request, CancellationToken cancellationToken)
        {
            var read = await transfers.OpenAsync(new LocalTransferRequest(request.ObjectKey, request.Query, request.Headers), cancellationToken).ConfigureAwait(false);
            return read is null ? null : new LocalMountDownload(read.Content, read.Length, read.ContentType, read.ContentDisposition);
        }
    }
}
