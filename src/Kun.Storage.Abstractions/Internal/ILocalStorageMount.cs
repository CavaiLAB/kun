namespace Kun.Storage.Internal;

// 文件组件与本地后端之间的内部约定。云存储实现只需实现 IFileStorage。
internal interface ILocalStorageMountFactory
{
    ILocalStorageMount Create(LocalMountOptions options);
}

internal sealed record LocalMountOptions(string Root, Uri Endpoint, TimeSpan DefaultLifetime, ReadOnlyMemory<byte> SigningKey,
    TimeProvider Clock, Func<string, bool> AcceptUploadKey, Func<string, bool> AcceptDownloadKey);

/// <summary>一个挂载的对象存储、签发和验证端口。</summary>
internal interface ILocalStorageMount
{
    /// <summary>挂载对应的对象存储。</summary>
    IFileStorage Storage { get; }
    /// <summary>签发指定类型、大小和时效的上传地址。</summary>
    ValueTask<PresignedUploadUrl> CreateUploadAsync(string objectKey, string contentType, long maxBytes, TimeSpan lifetime, CancellationToken cancellationToken = default);
    /// <summary>签发附件下载地址。</summary>
    ValueTask<PresignedDownloadUrl> CreateDownloadAsync(string objectKey, string fileName, TimeSpan lifetime, CancellationToken cancellationToken = default);
    /// <summary>验签后向对象写入内容。</summary>
    ValueTask<LocalMountResult> ReceiveAsync(LocalMountRequest request, Stream content, CancellationToken cancellationToken = default);
    /// <summary>验签后打开下载内容。</summary>
    ValueTask<LocalMountDownload?> OpenAsync(LocalMountRequest request, CancellationToken cancellationToken = default);
}

/// <summary>传输端点收到的对象键、原始查询和请求头。</summary>
internal sealed record LocalMountRequest(string ObjectKey, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers);

/// <summary>上传的存储结果。</summary>
internal enum LocalMountResult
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
internal sealed record LocalMountDownload(Stream Content, long Length, string ContentType, string ContentDisposition);
