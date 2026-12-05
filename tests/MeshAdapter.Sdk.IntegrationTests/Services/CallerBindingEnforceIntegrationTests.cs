using MeshAdapter.Sdk.IntegrationTests.Fixtures;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.CallerBinding;
using F = MeshAdapter.Sdk.IntegrationTests.Fixtures.CallerBindingEnforceFixture;

namespace MeshAdapter.Sdk.IntegrationTests.Services;

/// <summary>
///     The caller binding of channel triggers resolves a sender (phone number, e-mail address, Entra ID object id) to a user
///     through <c>System.Identity/VerifiedExternalIdentifier</c>. The built-in <c>IdentityAdministrationPolicy</c> targets that
///     type (and users and roles) and runs in <c>Enforce</c> on some tenants. The lookups open their session without a caller
///     context (system session), so the policy must not filter them; these tests prove it against the real runtime engine and
///     the real <c>System.Identity</c> model, with a control that the policy does filter a caller without the permission.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Sequential")]
public class CallerBindingEnforceIntegrationTests(F fixture) : IClassFixture<F>
{
    [Fact]
    public async Task Control_TheEnforcingPolicy_HidesTheBindingsFromACallerWithoutThePermission()
    {
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        var bindingType = new RtCkId<CkTypeId>(F.VerifiedExternalIdentifierCkTypeId);

        using (var system = await repository.GetSessionAsync())
        {
            var all = await repository.GetRtEntitiesByTypeAsync(system, bindingType, RtEntityQueryOptions.Create());
            all.Items.Should().HaveCount(3, "positive control: the system session reads every binding");
        }

        foreach (var caller in new[]
                 {
                     RtSecurityContext.ForUser("binding-roleless", []),
                     RtSecurityContext.ForUser("binding-unrelated", ["DashboardViewer"]),
                     RtSecurityContext.ForUser("binding-holder", [F.ProbeRoleName])
                 })
        {
            using var session = await repository.GetSessionAsync(caller);
            var visible = await repository.GetRtEntitiesByTypeAsync(session, bindingType, RtEntityQueryOptions.Create());
            visible.Items.Should().BeEmpty(
                "the policy is in Enforce and grants its permission to no role, so a caller session reads no binding");
        }

        var verdict = await fixture.GetService<IRtDataPermissionEvaluator>().EvaluateTypeAsync(repository,
            RtSecurityContext.ForUser("binding-roleless", []), bindingType, RtDataAction.Read,
            cancellationToken: TestContext.Current.CancellationToken);
        verdict.Decision.Should().Be(RtDataPermissionDecision.NotVisible);
    }

    [Fact]
    public async Task CkEmailUserLookup_ResolvesTheBoundUser_UnderEnforce()
    {
        var lookup = fixture.CreateLookup<CkEmailUserLookup>();

        // The sender's spelling differs in letter case; the lookup normalizes it like the write path does.
        var record = await lookup.FindByEmailAddressAsync(fixture.TenantId, F.EmailAddress.ToUpperInvariant(),
            TestContext.Current.CancellationToken);

        record.Should().NotBeNull("the e-mail lookup reads with a system session, which no data policy filters");
        record!.SubjectId.Should().Be(fixture.ProbeUserRtId);
        record.Roles.Should().Equal(F.ProbeRoleName);
        record.EnrollmentTrust.Should().Be(CallerTrustLevel.Strong);
    }

    [Fact]
    public async Task CkPhoneUserLookup_ResolvesTheBoundUser_UnderEnforce()
    {
        var lookup = fixture.CreateLookup<CkPhoneUserLookup>();

        var record = await lookup.FindByPhoneNumberAsync(fixture.TenantId, F.PhoneNumber,
            TestContext.Current.CancellationToken);

        record.Should().NotBeNull("the phone lookup reads with a system session, which no data policy filters");
        record!.SubjectId.Should().Be(fixture.ProbeUserRtId);
        record.Roles.Should().Equal(F.ProbeRoleName);
        record.EnrollmentTrust.Should().Be(CallerTrustLevel.Strong);
    }

    [Fact]
    public async Task CkEntraIdUserLookup_ResolvesTheBoundUser_UnderEnforce()
    {
        var lookup = fixture.CreateLookup<CkEntraIdUserLookup>();

        var record = await lookup.FindByObjectIdAsync(fixture.TenantId, F.EntraIdObjectId,
            TestContext.Current.CancellationToken);

        record.Should().NotBeNull("the Entra ID lookup reads with a system session, which no data policy filters");
        record!.SubjectId.Should().Be(fixture.ProbeUserRtId);
        record.Roles.Should().Equal(F.ProbeRoleName);
        record.EnrollmentTrust.Should().Be(CallerTrustLevel.Strong);
    }

    [Fact]
    public async Task Lookups_OfAnUnboundValue_StayUnresolved_UnderEnforce()
    {
        var ct = TestContext.Current.CancellationToken;

        (await fixture.CreateLookup<CkEmailUserLookup>()
            .FindByEmailAddressAsync(fixture.TenantId, "nobody@example.invalid", ct)).Should().BeNull();
        (await fixture.CreateLookup<CkPhoneUserLookup>()
            .FindByPhoneNumberAsync(fixture.TenantId, "+430000000000", ct)).Should().BeNull();
        (await fixture.CreateLookup<CkEntraIdUserLookup>()
            .FindByObjectIdAsync(fixture.TenantId, "00000000-0000-0000-0000-000000000000", ct)).Should().BeNull();
    }
}
