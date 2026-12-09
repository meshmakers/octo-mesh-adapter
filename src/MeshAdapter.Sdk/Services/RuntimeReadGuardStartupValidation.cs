using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services;

/// <summary>
///     AB#10713: validates the <c>RuntimeReadGuard</c> section when the adapter starts, not only at the first pipeline
///     read. Resolving <see cref="RtReadPaging" /> creates the engine's read guard and read cap, which log a wrong
///     configuration at once (event 41002: an unbindable section - an error in mode <c>Enforce</c> -, a cap below 1, or
///     a <c>DefaultTake</c> above the effective maximum). It changes no setting and never fails the start.
/// </summary>
public sealed class RuntimeReadGuardStartupValidation(IServiceProvider services) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = services.GetService<RtReadPaging>()?.PageSize;
        }
        catch
        {
            // Observability only: the read path reports and decides again on every read.
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
