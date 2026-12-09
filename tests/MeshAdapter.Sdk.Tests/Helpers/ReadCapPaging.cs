using System.Diagnostics.Metrics;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshAdapter.Sdk.Tests.Helpers;

/// <summary>
///     AB#10713: an <see cref="RtReadPaging" /> with the real read cap (<see cref="RuntimeReadCapPolicy" />) on given
///     options, for node-level tests of the cap wiring. Dispose it to dispose the meters.
/// </summary>
public sealed class ReadCapPaging : IDisposable
{
    private readonly MeterFactory _meters = new();

    public ReadCapPaging(RuntimeReadGuardOptions options, int pageSize = RuntimeReadGuardOptions.DefaultMaxTake)
    {
        Paging = new RtReadPaging(() => pageSize, NullLogger.Instance,
            RuntimeReadCapPolicy.Create(() => options, NullLogger.Instance, _meters));
    }

    public RtReadPaging Paging { get; }

    public void Dispose() => _meters.Dispose();

    private sealed class MeterFactory : IMeterFactory
    {
        private readonly List<Meter> _created = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, this);
            lock (_created)
            {
                _created.Add(meter);
            }

            return meter;
        }

        public void Dispose()
        {
            lock (_created)
            {
                foreach (var meter in _created)
                {
                    meter.Dispose();
                }
            }
        }
    }
}
