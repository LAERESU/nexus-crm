using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NexUS.BuildingBlocks.Observability;
using NexUS.Tasks.Application.Abstractions;
using NexUS.Tasks.Domain.Projects;
using NexUS.Tasks.Infrastructure.Persistence;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace NexUS.Tasks.Infrastructure.Projects;

/// <summary>Alamat dan kebijakan resilience panggilan ke Project Service (<c>Services:Project</c>).</summary>
public sealed class ProjectServiceOptions
{
    public const string SectionName = "Services:Project";

    /// <summary>Kosong berarti tanpa fallback HTTP: hanya read model yang dipakai.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Batas waktu per percobaan (CONTEXT.md bagian 3: timeout, retry, circuit breaker).</summary>
    public double TimeoutSeconds { get; set; } = 2;

    public int RetryCount { get; set; } = 2;
    public int RetryDelayMilliseconds { get; set; } = 200;

    /// <summary>Lama circuit terbuka setelah terlalu banyak kegagalan; selama itu panggilan langsung gagal.</summary>
    public int BreakSeconds { get; set; } = 30;
}

/// <summary>Project Service tidak memberi jawaban yang bisa dipakai; <see cref="Reason"/> untuk log.</summary>
public sealed class ProjectServiceUnavailableException(string reason, Exception? inner = null) : Exception(reason, inner)
{
    public string Reason => Message;
}

/// <summary>Anggota proyek menurut Project Service (<c>GET /api/v1/projects/{id}/members</c>).</summary>
public sealed class ProjectServiceClient(IHttpClientFactory httpClients, IHttpContextAccessor accessor, IOptions<ProjectServiceOptions> options)
{
    public const string HttpClientName = "nexus-project-service";
    public const int PageSize = 100;
    public const int MaxPages = 50;

    private sealed record MemberPage(List<Member>? Items, long TotalCount);

    private sealed record Member(Guid UserId, string? Role, bool? IsActive);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.BaseUrl);

    /// <summary>
    /// User yang bisa ditugaskan: anggota bukan pengamat yang tidak diketahui nonaktif. Melempar
    /// <see cref="ProjectServiceUnavailableException"/> bila jawabannya tidak bisa dipakai (ditolak, tidak dikenal, isi rusak,
    /// atau terlalu banyak anggota), dan exception HTTP/Polly bila service gagal dihubungi.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> GetAssignableMembersAsync(Guid projectId, CancellationToken ct)
    {
        // Token user diteruskan: Project Service memeriksa sendiri hak baca user atas proyek ini.
        var authorization = accessor.HttpContext?.Request.Headers.Authorization.ToString();
        var client = httpClients.CreateClient(HttpClientName);
        var result = new HashSet<Guid>();

        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new ProjectServiceUnavailableException($"anggota proyek lebih dari {MaxPages * PageSize}; daftar tidak dibaca lengkap");

            using var request = new HttpRequestMessage(HttpMethod.Get, $"api/v1/projects/{projectId:D}/members?page={page}&size={PageSize}");
            if (!string.IsNullOrWhiteSpace(authorization)) request.Headers.TryAddWithoutValidation("Authorization", authorization);

            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                throw new ProjectServiceUnavailableException($"Project Service menolak permintaan ({(int)response.StatusCode})");
            response.EnsureSuccessStatusCode();

            MemberPage? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync<MemberPage>(ct);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                throw new ProjectServiceUnavailableException("isi jawaban Project Service tidak valid", ex);
            }

            if (body?.Items is null) throw new ProjectServiceUnavailableException("jawaban Project Service tanpa daftar anggota");

            foreach (var member in body.Items.Where(m =>
                         !string.Equals(m.Role, "viewer", StringComparison.OrdinalIgnoreCase) && m.IsActive != false))
                result.Add(member.UserId);

            if ((long)page * PageSize >= body.TotalCount) return result;
        }
    }
}

/// <inheritdoc />
public sealed class ProjectMembership(TaskDbContext db, ProjectServiceClient projectService, ILogger<ProjectMembership> logger) : IProjectMembership
{
    public async Task<IReadOnlyList<Guid>> FindUnassignableAsync(Guid projectId, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToList();
        var known = await db.ProjectMemberRefs.AsNoTracking()
            .Where(m => m.ProjectId == projectId && ids.Contains(m.UserId) && !m.IsRemoved && m.Role != ProjectMemberRef.Viewer)
            .Select(m => m.UserId)
            .ToListAsync(ct);
        var missing = ids.Except(known).ToList();
        if (missing.Count == 0 || !projectService.IsConfigured) return missing;

        // Read model bisa tertinggal (event MemberAdded belum tiba): tanyakan Project Service untuk sisanya saja.
        try
        {
            var remote = await projectService.GetAssignableMembersAsync(projectId, ct);
            return missing.Where(id => !remote.Contains(id)).ToList();
        }
        catch (ProjectServiceUnavailableException ex)
        {
            logger.LogWarning("Jawaban Project Service untuk proyek {ProjectId} tidak bisa dipakai ({Reason}); memakai read model",
                projectId, ex.Reason);
            return missing;
        }
        catch (Exception ex) when (ex is HttpRequestException or BrokenCircuitException or TimeoutRejectedException
                                       or TaskCanceledException { CancellationToken.IsCancellationRequested: false })
        {
            // Project Service mati atau lambat: validasi tetap jalan dari read model (story NX-034).
            logger.LogWarning(ex, "Project Service tidak bisa dihubungi untuk proyek {ProjectId}; memakai read model", projectId);
            return missing;
        }
    }
}

public static class ProjectServiceClientExtensions
{
    /// <summary>HTTP client Project Service dengan timeout per percobaan, retry, dan circuit breaker (Polly).</summary>
    public static IServiceCollection AddProjectServiceClient(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ProjectServiceOptions>(configuration.GetSection(ProjectServiceOptions.SectionName));
        services.AddHttpContextAccessor();
        services.AddScoped<ProjectServiceClient>();

        services.AddHttpClient(ProjectServiceClient.HttpClientName)
            .ConfigureHttpClient((sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<ProjectServiceOptions>>().Value;
                if (!string.IsNullOrWhiteSpace(options.BaseUrl)) client.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
            })
            .AddCorrelationIdPropagation() // X-Correlation-Id ikut diteruskan (CONTEXT.md bagian 6)
            .AddResilienceHandler("project-service", (pipeline, context) =>
            {
                var options = context.ServiceProvider.GetRequiredService<IOptions<ProjectServiceOptions>>().Value;
                pipeline
                    .AddRetry(new HttpRetryStrategyOptions
                    {
                        MaxRetryAttempts = Math.Max(0, options.RetryCount),
                        Delay = TimeSpan.FromMilliseconds(Math.Max(0, options.RetryDelayMilliseconds)),
                        BackoffType = DelayBackoffType.Exponential,
                        UseJitter = true,
                    })
                    .AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                    {
                        FailureRatio = 0.5,
                        MinimumThroughput = 5,
                        SamplingDuration = TimeSpan.FromSeconds(30),
                        BreakDuration = TimeSpan.FromSeconds(Math.Max(1, options.BreakSeconds)),
                    })
                    .AddTimeout(TimeSpan.FromSeconds(Math.Max(0.1, options.TimeoutSeconds)));
            });

        return services;
    }
}
