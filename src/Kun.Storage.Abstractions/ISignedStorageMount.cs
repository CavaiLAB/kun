namespace Kun.Storage;

/// <summary>通过宿主登记的后端工厂创建彼此独立的存储挂载。</summary>
public interface ISignedStorageMountFactory
{
    /// <summary>宿主登记的后端类型。</summary>
    string Kind { get; }
    /// <summary>使用该挂载的根路径、入口、密钥和对象键策略创建存储。</summary>
    ISignedStorageMount Create(string root, Uri endpoint, TimeSpan defaultLifetime, ReadOnlyMemory<byte> signingKey,
        TimeProvider clock, Func<string, bool> acceptUploadKey, Func<string, bool> acceptDownloadKey);
}

/// <summary>一个挂载的对象存储、签发和验证端口。</summary>
public interface ISignedStorageMount
{
    /// <summary>挂载对应的对象存储。</summary>
    IFileStorage Storage { get; }
    /// <summary>签发指定类型、大小和时效的上传地址。</summary>
    ValueTask<PresignedUploadUrl> CreateUploadAsync(Uri endpoint, string objectKey, string contentType, long maxBytes, TimeSpan lifetime, CancellationToken cancellationToken = default);
    /// <summary>签发附件下载地址。</summary>
    ValueTask<PresignedDownloadUrl> CreateDownloadAsync(Uri endpoint, string objectKey, string fileName, TimeSpan lifetime, CancellationToken cancellationToken = default);
    /// <summary>验签后向对象写入内容。</summary>
    ValueTask<StorageTransferResult> ReceiveAsync(StorageTransferRequest request, Stream content, CancellationToken cancellationToken = default);
    /// <summary>验签后打开下载内容。</summary>
    ValueTask<StorageTransferDownload?> OpenAsync(StorageTransferRequest request, CancellationToken cancellationToken = default);
}

/// <summary>传输端点收到的对象键、原始查询和请求头。</summary>
public sealed record StorageTransferRequest(string ObjectKey, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers);

/// <summary>上传的存储结果。</summary>
public enum StorageTransferResult
{
    /// <summary>内容已写入。</summary>
    Stored,
    /// <summary>签名或请求无效。</summary>
    Rejected,
    /// <summary>对象已存在。</summary>
    Conflict,
    /// <summary>内容超过签名中的大小上限。</summary>
    TooLarge
}

/// <summary>经验证的下载流及响应元数据。</summary>
public sealed record StorageTransferDownload(Stream Content, long Length, string ContentType, string ContentDisposition);
