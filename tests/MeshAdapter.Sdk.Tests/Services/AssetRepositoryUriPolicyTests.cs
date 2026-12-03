using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Xunit;

namespace MeshAdapter.Sdk.Tests.Services;

/// <summary>
///     AB#10404: one test row per abuse case of the asset repository URL invariant (https unless the host is
///     cluster-internal). Reference: Ariadne's 21 bypass probes on octo-helm-core #56 (AB#9563 comment 6718198) and the
///     invariant comment on AB#10404. The same rows run against the communication operator's policy; the chart rows are in tests/chart/test-chart.sh.
/// </summary>
public class AssetRepositoryUriPolicyTests
{
    [Theory]
    // Plain http to a public host.
    [InlineData("http://public.example.com/", "PlainHttpToPublicHost")]
    // ".svc" as a label in the middle of a public name.
    [InlineData("http://a.svc.example.com/", "PlainHttpToPublicHost")]
    // A cluster suffix followed by a port and a public name.
    [InlineData("http://a.svc.cluster.local:80.evil.com/", "Malformed")]
    // Backslash in the host (parsers disagree where the host ends), over http and https.
    [InlineData(@"http://svc.ns.svc\evil.com/", "Malformed")]
    [InlineData(@"https://assets.example.com\evil/", "Malformed")]
    // Two ports.
    [InlineData("http://a.svc:80:80/", "Malformed")]
    // Trailing dot, empty label, label starting with '-'.
    [InlineData("http://a.svc./", "Malformed")]
    [InlineData("http://asset-repo..svc.cluster.local/", "PlainHttpToPublicHost")]
    [InlineData("http://-a.svc/", "Malformed")]
    // Percent-encoded dot in the host.
    [InlineData("http://a%2esvc/", "Malformed")]
    // ".svc" only in the path.
    [InlineData("http://public.example.com/x.svc", "PlainHttpToPublicHost")]
    [InlineData("http://public.example.com/.svc.cluster.local/", "PlainHttpToPublicHost")]
    // Upper-case label and upper-case scheme.
    [InlineData("http://Asset-Repo.octo.svc.cluster.local/", "PlainHttpToPublicHost")]
    // Upper-case cluster suffix, a suffix extended by a public domain, a trailing dot (absolute name).
    [InlineData("http://asset-repo.octo.svc.Cluster.Local/", "PlainHttpToPublicHost")]
    [InlineData("http://asset-repo.octo.svc.cluster.local.evil.com/", "PlainHttpToPublicHost")]
    [InlineData("http://asset-repo.octo.svc.cluster.local./", "Malformed")]
    [InlineData("HTTP://asset-repo.octo.svc/", "Malformed")]
    [InlineData("Https://assets.example.com/", "Malformed")]
    // One slash only.
    [InlineData("http:/asset-repo.octo.svc/", "Malformed")]
    // Blank in the host.
    [InlineData("http://asset repo.octo.svc/", "Malformed")]
    // Empty host.
    [InlineData("http://:80/", "Malformed")]
    [InlineData("https://:443/", "Malformed")]
    // IPv6 literal, also for https.
    [InlineData("http://[::1]/", "Malformed")]
    [InlineData("https://[2001:db8::1]/", "Malformed")]
    // Non-numeric port.
    [InlineData("http://asset-repo.octo.svc:abc/", "Malformed")]
    // Integer and hex IPv4 literals (resolve to a public address) over http.
    [InlineData("http://3405803783/", "PlainHttpToPublicHost")]
    [InlineData("http://0xcb007107/", "PlainHttpToPublicHost")]
    [InlineData("http://203.0.113.7/", "PlainHttpToPublicHost")]
    // User info, over http and https.
    [InlineData("http://leakuser:leakpw@asset-repo.octo.svc/", "Malformed")]
    [InlineData("https://leakuser:leakpw@assets.example.com/", "Malformed")]
    // Query and fragment.
    [InlineData("https://assets.example.com/?x=1", "Malformed")]
    [InlineData("https://assets.example.com/#f", "Malformed")]
    // Trailing newline ('$' would accept it, '\z' does not).
    [InlineData("http://asset-repo.octo.svc/\n", "Malformed")]
    // Other schemes and relative values.
    [InlineData("ftp://assets.example.com/", "Malformed")]
    [InlineData("asset-repo.octo.svc", "Malformed")]
    // Accepted: https to a public host with port and path, the cluster-internal forms over http.
    [InlineData("https://assets.example.com:8443/base/", "Accepted")]
    [InlineData("https://203.0.113.7/", "Accepted")]
    [InlineData("http://octo-mesh-asset-rep-services.octo.svc.cluster.local/", "Accepted")]
    [InlineData("http://asset-repo.octo.svc.cluster.local:8080/base/", "Accepted")]
    [InlineData("http://web-0.web.octo.svc.cluster.local/", "Accepted")]
    [InlineData("https://asset-repo/", "Accepted")]
    // Abuse case 1: a bare service name can resolve off-cluster through the DNS search domains.
    [InlineData("http://asset-repo:8080/", "PlainHttpToPublicHost")]
    [InlineData("http://asset-repo", "PlainHttpToPublicHost")]
    // Abuse case 2: a short *.svc name goes through the search list too.
    [InlineData("http://octo-mesh-asset-rep-services.octo.svc/", "PlainHttpToPublicHost")]
    [InlineData("http://asset-repo.octo.svc:8080/", "PlainHttpToPublicHost")]
    // Abuse case 3: no namespace label.
    [InlineData("http://asset-repo.svc.cluster.local/", "PlainHttpToPublicHost")]
    [InlineData("http://svc.cluster.local/", "PlainHttpToPublicHost")]
    // A cluster domain other than cluster.local needs https.
    [InlineData("http://asset-repo.octo.svc.k8s.example/", "PlainHttpToPublicHost")]
    // Not set.
    [InlineData("", "NotSet")]
    [InlineData("   ", "NotSet")]
    public void Evaluate_AbuseCase(string value, string expected)
    {
        Assert.Equal(expected, AssetRepositoryUriPolicy.Evaluate(value).ToString());
    }

    [Fact]
    public void Evaluate_Null_IsNotSet()
    {
        Assert.Equal(AssetRepositoryUriVerdict.NotSet, AssetRepositoryUriPolicy.Evaluate(null));
    }

    [Fact]
    public void ReasonOf_OnlyRefusedVerdictsHaveOne()
    {
        Assert.Null(AssetRepositoryUriPolicy.ReasonOf(AssetRepositoryUriVerdict.NotSet));
        Assert.Null(AssetRepositoryUriPolicy.ReasonOf(AssetRepositoryUriVerdict.Accepted));
        Assert.Equal(AssetRepositoryUriPolicy.MalformedReason,
            AssetRepositoryUriPolicy.ReasonOf(AssetRepositoryUriVerdict.Malformed));
        Assert.Equal(AssetRepositoryUriPolicy.PlainHttpReason,
            AssetRepositoryUriPolicy.ReasonOf(AssetRepositoryUriVerdict.PlainHttpToPublicHost));
    }
}
