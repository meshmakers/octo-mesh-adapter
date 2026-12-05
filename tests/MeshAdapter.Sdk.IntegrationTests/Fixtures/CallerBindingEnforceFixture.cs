using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.IntegrationTests.Fixtures;

/// <summary>
///     The caller binding lookups (<c>CkEmailUserLookup</c>, <c>CkPhoneUserLookup</c>, <c>CkEntraIdUserLookup</c>) under an
///     enforcing data policy: the real <c>System.Identity</c> model (<see cref="SystemIdentitySnapshotCkModel" />), the real
///     data-permission resolver of the runtime engine, and in the system tenant one user with one role, one verified binding per
///     kind (phone, e-mail, Entra ID object id) and a <c>DataPolicy</c> in <c>Enforce</c> on the verified identifiers, users and
///     roles, granted to no role - the same shape as the built-in <c>IdentityAdministrationPolicy</c> (Read, Write, Delete,
///     scope All) with the identity types it targets. Everything is written through the repository with a system session, the
///     way the identity service writes them.
/// </summary>
public class CallerBindingEnforceFixture : PipelineExecutionFixture
{
    public const string VerifiedExternalIdentifierCkTypeId = "System.Identity/VerifiedExternalIdentifier";

    public const string UserCkTypeId = "System.Identity/User";

    public const string RoleCkTypeId = "System.Identity/Role";

    public const string ProbeUserName = "binding-probe-user";

    public const string ProbeUserEmail = "binding-probe-user@example.invalid";

    public const string ProbeRoleName = "BindingProbeRole";

    /// <summary>The normalized values the bindings store (E.164 phone number, lower-case e-mail, Entra ID object id).</summary>
    public const string PhoneNumber = "+431234567890";

    public const string EmailAddress = "binding-probe@example.invalid";

    public const string EntraIdObjectId = "7f1c2a9e-0d4b-4c3e-9a51-3b6d8e2f4a10";

    /// <summary>The CK types the enforcing policy targets.</summary>
    public static readonly string[] EnforcedTypes = [VerifiedExternalIdentifierCkTypeId, UserCkTypeId, RoleCkTypeId];

    private const int KindPhoneNumber = 0;
    private const int KindEmailAddress = 1;
    private const int KindEntraIdObjectId = 2;
    private const int TrustStrong = 2;
    private const int SourceAdmin = 1;
    private const int EnforcementModeEnforce = 0;
    private const int ScopeAll = 0;

    public string ProbeUserRtId { get; private set; } = string.Empty;

    public string TenantId { get; private set; } = string.Empty;

    protected override async Task InitializeServicesAsync()
    {
        Services.AddSystemIdentitySnapshotCkModel();

        await base.InitializeServicesAsync();

        var systemContext = GetSystemContext();
        var result = new OperationResult();
        await systemContext.ImportCkModelAsync(new CkModelId(SystemIdentitySnapshotCkModel.ModelFullName), result);
        if (result.HasErrors || result.HasFatalErrors)
        {
            throw new InvalidOperationException("Failed to import System.Identity: " +
                                                string.Join(", ", result.Messages.Select(m => m.MessageText)));
        }

        await SeedAsync();
    }

    private async Task SeedAsync()
    {
        var repository = GetSystemContext().GetSystemTenantRepository();
        TenantId = repository.TenantId;
        await repository.LoadCacheForTenantAsync(GetService<ICkCacheService>());

        var entities = new List<EntityUpdateInfo<RtEntity>>();
        var associations = new List<AssociationUpdateInfo>();

        var userType = new RtCkId<CkTypeId>(UserCkTypeId);
        var user = await repository.CreateTransientRtEntityByRtCkIdAsync(userType);
        user.SetAttributeValue("UserName", AttributeValueTypesDto.String, ProbeUserName);
        user.SetAttributeValue("NormalizedUserName", AttributeValueTypesDto.String, ProbeUserName.ToUpperInvariant());
        user.SetAttributeValue("Email", AttributeValueTypesDto.String, ProbeUserEmail);
        user.SetAttributeValue("NormalizedEmail", AttributeValueTypesDto.String, ProbeUserEmail.ToUpperInvariant());
        user.SetAttributeValue("EmailConfirmed", AttributeValueTypesDto.Boolean, true);
        user.SetAttributeValue("PhoneNumberConfirmed", AttributeValueTypesDto.Boolean, false);
        user.SetAttributeValue("TwoFactorEnabled", AttributeValueTypesDto.Boolean, false);
        user.SetAttributeValue("LockoutEnabled", AttributeValueTypesDto.Boolean, true);
        user.SetAttributeValue("AccessFailedCount", AttributeValueTypesDto.Integer, 0);
        user.SetAttributeValue("ResetPasswordOnLogin", AttributeValueTypesDto.Boolean, false);
        entities.Add(EntityUpdateInfo<RtEntity>.CreateInsert(userType, user));
        var userId = new RtEntityId(userType, user.RtId);

        var roleType = new RtCkId<CkTypeId>(RoleCkTypeId);
        var role = await repository.CreateTransientRtEntityByRtCkIdAsync(roleType);
        role.SetAttributeValue("Name", AttributeValueTypesDto.String, ProbeRoleName);
        role.SetAttributeValue("NormalizedName", AttributeValueTypesDto.String, ProbeRoleName.ToUpperInvariant());
        entities.Add(EntityUpdateInfo<RtEntity>.CreateInsert(roleType, role));
        associations.Add(AssociationUpdateInfo.CreateInsert(userId, new RtEntityId(roleType, role.RtId),
            new RtCkId<CkAssociationRoleId>("System.Identity/AssignedRole")));

        var bindingType = new RtCkId<CkTypeId>(VerifiedExternalIdentifierCkTypeId);
        foreach (var (kind, value) in new[]
                 {
                     (KindPhoneNumber, PhoneNumber), (KindEmailAddress, EmailAddress),
                     (KindEntraIdObjectId, EntraIdObjectId)
                 })
        {
            var binding = await repository.CreateTransientRtEntityByRtCkIdAsync(bindingType);
            binding.SetAttributeValue("IdentifierKind", AttributeValueTypesDto.Enum, kind);
            binding.SetAttributeValue("IdentifierValue", AttributeValueTypesDto.String, value);
            binding.SetAttributeValue("EnrollmentTrust", AttributeValueTypesDto.Enum, TrustStrong);
            binding.SetAttributeValue("RequiredMessageAuthentication", AttributeValueTypesDto.Boolean, false);
            binding.SetAttributeValue("Source", AttributeValueTypesDto.Enum, SourceAdmin);
            entities.Add(EntityUpdateInfo<RtEntity>.CreateInsert(bindingType, binding));
            associations.Add(AssociationUpdateInfo.CreateInsert(new RtEntityId(bindingType, binding.RtId), userId,
                new RtCkId<CkAssociationRoleId>("System.Identity/IdentifiesUser")));
        }

        var permissionType = new RtCkId<CkTypeId>(RtDataPermissionTypes.DataPermissionCkTypeId);
        var permission = await repository.CreateTransientRtEntityByRtCkIdAsync(permissionType);
        permission.SetAttributeValue("PermissionId", AttributeValueTypesDto.String, "test.callerBinding.identityAdministration");
        entities.Add(EntityUpdateInfo<RtEntity>.CreateInsert(permissionType, permission));

        var policyType = new RtCkId<CkTypeId>(RtDataPermissionTypes.DataPolicyCkTypeId);
        var policy = await repository.CreateTransientRtEntityByRtCkIdAsync(policyType);
        policy.SetAttributeValue("TargetCkTypeIds", AttributeValueTypesDto.StringArray, EnforcedTypes.ToList());
        policy.SetAttributeValue("Actions", AttributeValueTypesDto.StringArray, new List<string> { "Read", "Write", "Delete" });
        policy.SetAttributeValue("Scope", AttributeValueTypesDto.Enum, ScopeAll);
        policy.SetAttributeValue("EnforcementMode", AttributeValueTypesDto.Enum, EnforcementModeEnforce);
        policy.SetAttributeValue("ProtectBlueprintLocked", AttributeValueTypesDto.Boolean, false);
        entities.Add(EntityUpdateInfo<RtEntity>.CreateInsert(policyType, policy));
        associations.Add(AssociationUpdateInfo.CreateInsert(new RtEntityId(policyType, policy.RtId),
            new RtEntityId(permissionType, permission.RtId),
            new RtCkId<CkAssociationRoleId>(RtDataPermissionTypes.PolicyPermissionRoleId)));

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var apply = new OperationResult();
        await repository.ApplyChangesAsync(session, entities, associations, apply);
        if (apply.HasErrors || apply.HasFatalErrors)
        {
            throw new InvalidOperationException("Seeding the caller binding data failed: " +
                                                string.Join(", ", apply.Messages.Select(m => m.MessageText)));
        }

        await session.CommitTransactionAsync();
        ProbeUserRtId = user.RtId.ToString();

        GetService<IDataPermissionResolver>().Invalidate(TenantId);
    }

    /// <summary>Creates a lookup with the services of the test host.</summary>
    public T CreateLookup<T>() where T : class
    {
        EnsureInitialized();
        return ActivatorUtilities.CreateInstance<T>(Provider!);
    }
}
