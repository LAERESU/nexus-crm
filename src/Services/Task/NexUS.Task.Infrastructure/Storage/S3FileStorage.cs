using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NexUS.Tasks.Application.Attachments;

namespace NexUS.Tasks.Infrastructure.Storage;

/// <summary>Object storage S3-compatible (<c>Storage:S3</c>); lokal RustFS (ADR-0005).</summary>
public sealed class S3StorageOptions
{
    public const string SectionName = "Storage:S3";

    /// <summary>Alamat API S3 yang dipakai service (mis. <c>http://rustfs:9000</c> di compose).</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>
    /// Alamat S3 yang bisa dibuka browser, untuk URL unduh bertanda tangan (tanda tangan mencakup host). Kosong berarti sama
    /// dengan <see cref="ServiceUrl"/>.
    /// </summary>
    public string? PublicUrl { get; set; }

    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }
    public string Bucket { get; set; } = "nexus-task-attachments";
    public string Region { get; set; } = "us-east-1";

    /// <summary>Buat bucket bila belum ada (lokal). Produksi: bucket disiapkan saat provisioning (ADR-0013).</summary>
    public bool CreateBucketIfMissing { get; set; } = true;
}

public sealed class S3FileStorage : IFileStorage, IDisposable
{
    private readonly S3StorageOptions _options;
    private readonly AmazonS3Client _client;
    private readonly AmazonS3Client _publicClient;
    private readonly SemaphoreSlim _bucketLock = new(1, 1);
    private readonly string _publicUrl;
    private volatile bool _bucketReady;

    public S3FileStorage(IOptions<S3StorageOptions> options)
    {
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.ServiceUrl))
            throw new InvalidOperationException("Storage:S3:ServiceUrl wajib diisi untuk lampiran tugas.");

        _client = CreateClient(_options.ServiceUrl);
        _publicUrl = string.IsNullOrWhiteSpace(_options.PublicUrl) ? _options.ServiceUrl : _options.PublicUrl;
        _publicClient = ReferenceEquals(_publicUrl, _options.ServiceUrl) ? _client : CreateClient(_publicUrl);
    }

    private AmazonS3Client CreateClient(string serviceUrl) => new(
        new BasicAWSCredentials(_options.AccessKey, _options.SecretKey),
        new AmazonS3Config
        {
            ServiceURL = serviceUrl,
            ForcePathStyle = true, // RustFS/MinIO: bucket di path, bukan subdomain
            AuthenticationRegion = _options.Region,
            UseHttp = serviceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
        });

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct)
    {
        await EnsureBucketAsync(ct);
        content.Position = 0;
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            InputStream = content,
            AutoCloseStream = false,
            ContentType = contentType,
        }, ct);
    }

    public Task DeleteAsync(string key, CancellationToken ct) =>
        _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _options.Bucket, Key = key }, ct);

    public string GetDownloadUrl(string key, string fileName, string contentType, DateTimeOffset expiresAt)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = expiresAt.UtcDateTime,
            Protocol = _publicUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS,
        };
        // Selalu diunduh sebagai lampiran dengan nama asli, bukan dibuka di browser.
        request.ResponseHeaderOverrides.ContentDisposition = $"attachment; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
        request.ResponseHeaderOverrides.ContentType = contentType;
        return _publicClient.GetPreSignedURL(request);
    }

    private async Task EnsureBucketAsync(CancellationToken ct)
    {
        if (_bucketReady) return;
        await _bucketLock.WaitAsync(ct);
        try
        {
            if (_bucketReady) return;
            // Bucket yang sudah ada tidak butuh izin CreateBucket (kredensial produksi biasanya tidak punya).
            if (await Amazon.S3.Util.AmazonS3Util.DoesS3BucketExistV2Async(_client, _options.Bucket) || !_options.CreateBucketIfMissing)
            {
                _bucketReady = true;
                return;
            }

            try
            {
                await _client.PutBucketAsync(new PutBucketRequest { BucketName = _options.Bucket }, ct);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Conflict
                                               || ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
            {
                // Sudah ada.
            }

            _bucketReady = true;
        }
        finally
        {
            _bucketLock.Release();
        }
    }

    public void Dispose()
    {
        if (!ReferenceEquals(_publicClient, _client)) _publicClient.Dispose();
        _client.Dispose();
        _bucketLock.Dispose();
    }
}

public static class StorageServiceCollectionExtensions
{
    public static IServiceCollection AddTaskFileStorage(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<S3StorageOptions>(configuration.GetSection(S3StorageOptions.SectionName));
        services.AddSingleton<IFileStorage, S3FileStorage>();
        return services;
    }
}
