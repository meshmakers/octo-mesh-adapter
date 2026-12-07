using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.CallerBinding;
using Meshmakers.Octo.Services.Notifications.Generated.System.Notification.v2;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;

internal sealed record PreparedNotification(
    [property: JsonPropertyName("preferenceRtId")] string PreferenceRtId,
    [property: JsonPropertyName("stateRtId")] string? StateRtId,
    [property: JsonPropertyName("subjectId")] string? SubjectId,
    [property: JsonPropertyName("subject")] string Subject,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("renderingType")] string RenderingType,
    [property: JsonPropertyName("newCount")] int NewCount,
    [property: JsonPropertyName("processedUntil")] DateTime? ProcessedUntil,
    [property: JsonPropertyName("sentRows")] IReadOnlyList<SentRow> SentRows,
    [property: JsonPropertyName("queryRtId")] string QueryRtId,
    [property: JsonPropertyName("skipExistingRows")] bool SkipExistingRows,
    [property: JsonPropertyName("lease")] DateTime? Lease,
    [property: JsonPropertyName("sent")] bool Sent = false);

[NodeConfiguration(typeof(PrepareNotificationNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class PrepareNotificationNode(
    NodeDelegate next,
    IMeshEtlContext etlContext,
    ICkCacheService ckCacheService,
    ISubjectChannelLookup subjectChannelLookup,
    IAdapterEventService eventService,
    TimeProvider? timeProvider = null) : IPipelineNode
{
    private static readonly ConcurrentDictionary<string, string> UnknownTimeZones = new(StringComparer.Ordinal);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<PrepareNotificationNodeConfiguration>();

        var rawPreferenceRtId = dataContext.Get<string>(c.PreferenceRtIdPath);
        if (rawPreferenceRtId == null || !OctoObjectId.TryParse(rawPreferenceRtId, out var preferenceRtId))
        {
            throw MeshAdapterPipelineExecutionException.NotificationPreferenceRtIdInvalid(nodeContext,
                c.PreferenceRtIdPath, rawPreferenceRtId);
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var dryRun = nodeContext.PipelineExecutionMode?.IsDryRun == true;
        var repository = etlContext.TenantRepository;

        RtNotificationPreference? preference;
        RtNotificationSubscription? subscription = null;
        RtNotificationTemplate? template = null;
        RtPersistentQuery? query = null;
        RtNotificationDeliveryState? state = null;
        IReadOnlyList<RtNotificationPreference> recipients = [];

        // AB#5028 — SYSTEM by decision: preference, subscription, template, query definition and
        // delivery state are notification configuration and engine bookkeeping, not the recipient's
        // data. Under a read filter a hidden subscription would read as removed and stop the mails
        // without a trace. The query itself runs scoped, below.
        using (var session = await etlContext.GetSystemSessionAsync())
        {
            session.StartTransaction();
            preference = await repository.GetRtEntityByRtIdAsync<RtNotificationPreference>(session, preferenceRtId);
            if (preference != null)
            {
                subscription = await NotificationDeliveryStateStore
                    .FirstTargetAsync<RtNotificationPreference, RtNotificationSubscription>(repository, session,
                        preferenceRtId, SystemNotificationCkIds.RtCkPreferenceSubscriptionRoleId, GraphDirections.Outbound);
            }

            if (subscription is { Enabled: true })
            {
                template = await NotificationDeliveryStateStore
                    .FirstTargetAsync<RtNotificationSubscription, RtNotificationTemplate>(repository, session,
                        subscription.RtId, SystemNotificationCkIds.RtCkSubscriptionTemplateRoleId, GraphDirections.Outbound);
                query = await NotificationDeliveryStateStore
                    .FirstTargetAsync<RtNotificationSubscription, RtPersistentQuery>(repository, session,
                        subscription.RtId, SystemNotificationCkIds.RtCkSubscriptionQueryRoleId, GraphDirections.Outbound);
                state = await NotificationDeliveryStateStore.LoadAsync(repository, session, preferenceRtId);
                recipients = await NotificationDeliveryStateStore
                    .TargetsAsync<RtNotificationSubscription, RtNotificationPreference>(repository, session,
                        subscription.RtId, SystemNotificationCkIds.RtCkPreferenceSubscriptionRoleId, GraphDirections.Inbound);
            }

            await session.CommitTransactionAsync();
        }

        if (preference == null || subscription is not { Enabled: true })
        {
            nodeContext.Debug("Preference '{0}' is removed or its subscription is not deployed; nothing to send",
                preferenceRtId);
            return;
        }

        if (NotificationDigest.IsLeaseHeld(state?.RunningSince, now))
        {
            nodeContext.Debug("Preference '{0}' is still being processed since {1:O}; this tick is skipped",
                preferenceRtId, state!.RunningSince!.Value);
            return;
        }

        DateTime?[] configurationChanges =
        [
            preference.RtChangedDateTime, subscription.RtChangedDateTime, template?.RtChangedDateTime,
            query?.RtChangedDateTime
        ];
        if (NotificationDigest.IsBackingOff(state?.LastError, state?.RtChangedDateTime, now,
                configurationChanges.Max()))
        {
            nodeContext.Debug("Preference '{0}' failed at {1:O}; it is retried {2} after the failure",
                preferenceRtId, state!.RtChangedDateTime!.Value, NotificationDigest.RetryDelay);
            return;
        }

        var stateRtId = state?.RtId;
        DateTime? lease = null;
        // The label reaches log lines and events: it never falls back to the subject id.
        var recipientLabel = PreferenceLabel(preference);

        try
        {
            var subscriptionName = subscription.Name ?? subscription.RtId.ToString();
            if (template == null)
            {
                throw MeshAdapterPipelineExecutionException.NotificationSubscriptionIncomplete(nodeContext,
                    subscriptionName, "notification template");
            }

            if (query == null)
            {
                throw MeshAdapterPipelineExecutionException.NotificationSubscriptionIncomplete(nodeContext,
                    subscriptionName, "query");
            }

            if (query is not RtSimpleRtQuery simpleQuery)
            {
                throw MeshAdapterPipelineExecutionException.NotificationQueryNotSupported(nodeContext, subscriptionName,
                    query.GetType().Name);
            }

            // AB#8049: the subscription's stored query must not filter, sort, search or select by a Hidden attribute:
            // whether a notification is sent would answer a guess, and a column would put the value into the message.
            await RtAttributeAccessGuard.EnsureCacheLoadedAsync(etlContext, ckCacheService);
            RtAttributeAccessGuard.EnsureStoredQueryNotHidden(ckCacheService, etlContext.TenantId,
                nodeContext.NodePath.ToString(), simpleQuery);

            if (SimpleRtQueryExecution.FiltersThroughAssociations(simpleQuery))
            {
                throw MeshAdapterPipelineExecutionException.NotificationQueryFiltersThroughAssociations(nodeContext,
                    subscriptionName);
            }

            if (SimpleRtQueryExecution.NavigatesInFilterMode(simpleQuery))
            {
                throw MeshAdapterPipelineExecutionException.NotificationQueryNavigatesInFilterMode(nodeContext,
                    subscriptionName);
            }

            var queryRtId = query.RtId.ToString();
            var skipExistingRows = preference.SkipExistingRows != false;
            var memory = NotificationDeliveryStateStore.MemoryOf(state);
            var otherRecipient = memory?.SubjectId != null && memory.SubjectId != preference.SubjectId;
            var plan = NotificationDigest.Plan(memory, preference.SubjectId, skipExistingRows, queryRtId,
                NotificationDigest.StartOf(preference.RtCreationDateTime, subscription.DeployedAt),
                preference.RtChangedDateTime, subscription.RtChangedDateTime, now);
            var sentRtIds = plan.SentRows.Select(row => new OctoObjectId(row.RtId)).ToList();

            NotificationDigestDecision decision;
            IReadOnlyList<NotificationCandidate> page;
            // AB#5028 — scoped: the query reads tenant business data under the pipeline's identity.
            using (var scopedSession = await etlContext.GetScopedSessionAsync())
            {
                scopedSession.StartTransaction();
                page = await SimpleRtQueryExecution.FindChangedAsync(repository, ckCacheService,
                    scopedSession, simpleQuery, plan.ReadFrom, sentRtIds, NotificationDigest.RowsPerRun);
                decision = NotificationDigest.Decide(plan, page, now);

                await scopedSession.CommitTransactionAsync();
            }

            if (decision.Action != NotificationDigestAction.Send)
            {
                var unchanged = NotificationDigest.MemoryUnchanged(memory, decision, queryRtId, preference.SubjectId,
                    skipExistingRows);
                if (!dryRun && NotificationDigest.NeedsIdleWrite(decision.Action, unchanged, state?.LastError,
                        state?.LastRunAt, now))
                {
                    await NotificationDeliveryStateStore.SaveAsync(etlContext, stateRtId, preferenceRtId,
                        new NotificationDeliveryStateChange(ProcessedUntil: decision.ProcessedUntil,
                            SentRows: unchanged ? null : decision.SentRows, QueryRtId: queryRtId,
                            SubjectId: preference.SubjectId, SkipExistingRows: skipExistingRows, LastRunAt: now,
                            ClearLastError: true, ClearLastSentAt: otherRecipient),
                        NotificationDeliveryStateStore.Unleased(now, NotificationDigest.LeaseExpiry));
                }

                if (plan is { Restarted: true, ReadFrom: { } startedAt })
                {
                    nodeContext.Info("Start of preference '{0}': rows changed after {1:O} are new, none yet",
                        preferenceRtId, startedAt);
                }
                else
                {
                    nodeContext.Debug("Nothing new for preference '{0}'", preferenceRtId);
                }
                return;
            }

            var recipientUser = string.IsNullOrWhiteSpace(preference.SubjectId)
                ? null
                : await subjectChannelLookup.FindBySubjectIdAsync(etlContext.TenantId, preference.SubjectId);
            if (recipientUser == null)
            {
                throw MeshAdapterPipelineExecutionException.NotificationRecipientMissing(nodeContext, subscriptionName,
                    preference.RtId.ToString());
            }

            recipientLabel = RecipientLabel(recipientUser, preference);
            if (NotificationDigest.HasOlderTwin(AsRecipient(preference), recipients.Select(AsRecipient)))
            {
                throw MeshAdapterPipelineExecutionException.NotificationRecipientDuplicate(nodeContext, subscriptionName,
                    recipientLabel);
            }

            if (!dryRun)
            {
                var leased = await NotificationDeliveryStateStore.TryAcquireLeaseAsync(etlContext, stateRtId,
                    preferenceRtId, now, NotificationDigest.LeaseExpiry);
                if (leased == null)
                {
                    nodeContext.Debug("Preference '{0}' was taken by another run; this tick is skipped", preferenceRtId);
                    return;
                }

                stateRtId = leased.RtId;
                lease = NotificationDeliveryStateStore.LeaseAt(now);
                if (leased.LastRunAt != state?.LastRunAt)
                {
                    await NotificationDeliveryStateStore.SaveHeldAsync(etlContext, leased.RtId, preferenceRtId,
                        new NotificationDeliveryStateChange(ReleaseLease: true), lease.Value);
                    nodeContext.Debug("Preference '{0}' was handled by another run after this one read it; this tick is skipped",
                        preferenceRtId);
                    return;
                }
            }

            var requested = decision.NewRtIds.Take(NotificationDigest.MaxRowsPerMail).ToList();
            QueryResult result;
            // AB#5028 — scoped, as above: only the rows the mail lists are read in full.
            using (var scopedSession = await etlContext.GetScopedSessionAsync())
            {
                scopedSession.StartTransaction();
                result = await SimpleRtQueryExecution.RunForRtIdsAsync(etlContext, ckCacheService, scopedSession,
                    simpleQuery, requested.Select(rtId => new OctoObjectId(rtId)).ToList());
                await scopedSession.CommitTransactionAsync();
            }

            var readRtIds = result.Rows.Select(row => row.RtId.ToString()!).ToHashSet(StringComparer.Ordinal);
            var listed = NotificationDigest.Reconcile(plan, page, decision, requested, readRtIds, now);
            if (listed == null)
            {
                await WarnAsync(nodeContext, subscription,
                    $"Notification '{subscriptionName}' for recipient {recipientLabel}: none of the {requested.Count} new row(s) could be read for the mail, so nothing was sent");
                if (lease is { } heldLease)
                {
                    await NotificationDeliveryStateStore.SaveHeldAsync(etlContext, stateRtId!.Value, preferenceRtId,
                        new NotificationDeliveryStateChange(ReleaseLease: true), heldLease);
                }
                return;
            }

            if (listed.NewRtIds.Count < decision.NewRtIds.Count)
            {
                await WarnAsync(nodeContext, subscription,
                    $"Notification '{subscriptionName}' for recipient {recipientLabel}: {decision.NewRtIds.Count - listed.NewRtIds.Count} new row(s) could not be read for the mail and stay unsent");
                decision = listed;
            }

            var newRows = result.Rows.Select(row => (IReadOnlyList<object?>)row.Values).ToList();

            var renderingType = template.RenderingType.ToString();
            var bodyKind = EMailSenderNode2.ResolveBodyFormat(renderingType, BodyFormats.Markdown) ==
                           BodyFormats.PlainText
                ? NotificationBodyKind.Plain
                : NotificationBodyKind.Markup;

            var timeZone = await ResolveTimeZoneAsync(nodeContext, subscription, preference, recipientLabel);
            RenderedNotification rendered;
            try
            {
                rendered = NotificationDigest.Render(template.SubjectTemplate, template.BodyTemplate, bodyKind,
                    result.Columns.Select(column => column.Header).ToList(), newRows,
                    timeZone, decision.NewRtIds.Count, simpleQuery.Name);
            }
            catch (NotificationRenderException ex)
            {
                throw MeshAdapterPipelineExecutionException.NotificationRenderFailed(nodeContext, subscriptionName, ex);
            }

            dataContext.Set(c.TargetPath, new PreparedNotification(preferenceRtId.ToString(), stateRtId?.ToString(),
                    preference.SubjectId, rendered.Subject, rendered.Body, renderingType, decision.NewRtIds.Count,
                    decision.ProcessedUntil, decision.SentRows, queryRtId, skipExistingRows, lease),
                c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);
            await next(dataContext, nodeContext);
        }
        catch (Exception ex) when (!dryRun)
        {
            try
            {
                var sent = dataContext.TryGet<PreparedNotification>(c.TargetPath, out var sentNotification) &&
                           sentNotification is { Sent: true };
                var change = sent
                    ? new NotificationDeliveryStateChange(ProcessedUntil: sentNotification!.ProcessedUntil,
                        SentRows: sentNotification.SentRows, QueryRtId: sentNotification.QueryRtId,
                        SubjectId: sentNotification.SubjectId, SkipExistingRows: sentNotification.SkipExistingRows,
                        LastRunAt: now, LastSentAt: now,
                        LastError: ex.Message, ReleaseLease: lease != null)
                    : new NotificationDeliveryStateChange(LastError: ex.Message, ReleaseLease: lease != null);
                if (lease is { } held)
                {
                    await NotificationDeliveryStateStore.SaveHeldAsync(etlContext, stateRtId!.Value, preferenceRtId,
                        change, held);
                }
                else
                {
                    await NotificationDeliveryStateStore.SaveAsync(etlContext, stateRtId, preferenceRtId, change,
                        NotificationDeliveryStateStore.Unleased(now, NotificationDigest.LeaseExpiry));
                }
            }
            catch (Exception bookkeepingException)
            {
                await WarnAsync(nodeContext, subscription,
                    $"Notification '{subscription.Name ?? subscription.RtId.ToString()}' for recipient {recipientLabel}: the failure could not be recorded on the recipient: {bookkeepingException.Message}");
            }

            throw;
        }
    }

    private static NotificationRecipient AsRecipient(RtNotificationPreference preference) =>
        new(preference.RtId.ToString(), preference.SubjectId, preference.RtCreationDateTime);

    private async Task WarnAsync(INodeContext nodeContext, RtNotificationSubscription subscription, string message)
    {
        nodeContext.Warning("{0}", message);
        await eventService.StoreWarningEventAsync(etlContext.TenantId, message,
            new RtEntityId(SystemNotificationCkIds.RtCkNotificationSubscriptionTypeId, subscription.RtId));
    }

    /// <summary>
    /// Names a recipient in log lines, warnings and events: e-mail, then user name, then the notification
    /// preference rtId — never the user's subject id.
    /// </summary>
    internal static string RecipientLabel(SubjectChannelRecord user, RtNotificationPreference preference) =>
        RecipientLabel(user, preference.RtId.ToString());

    /// <summary>
    /// The one recipient label of the notification nodes (<c>PrepareNotification@1</c> and
    /// <c>CommitNotificationState@1</c>): e-mail, then user name, then <c>preference &lt;rtId&gt;</c> when the
    /// user is unknown or has neither — never the user's subject id.
    /// </summary>
    internal static string RecipientLabel(SubjectChannelRecord? user, string preferenceRtId) =>
        user?.Email is { } email && !string.IsNullOrWhiteSpace(email) ? email
        : user?.Name is { } name && !string.IsNullOrWhiteSpace(name) ? name
        : $"preference {preferenceRtId}";

    internal static string PreferenceLabel(RtNotificationPreference preference) =>
        RecipientLabel(null, preference.RtId.ToString());

    private async Task<TimeZoneInfo> ResolveTimeZoneAsync(INodeContext nodeContext, RtNotificationSubscription subscription,
        RtNotificationPreference preference, string recipientLabel)
    {
        var key = $"{etlContext.TenantId}/{preference.RtId}";
        var timeZone = preference.TimeZone;
        if (string.IsNullOrWhiteSpace(timeZone))
        {
            UnknownTimeZones.TryRemove(key, out _);
            return TimeZoneInfo.Utc;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone))
        {
            UnknownTimeZones.TryRemove(key, out _);
            return zone;
        }

        if (UnknownTimeZones.TryGetValue(key, out var reported) && reported == timeZone)
        {
            nodeContext.Debug("Time zone '{0}' is unknown; dates are shown in UTC", timeZone);
            return TimeZoneInfo.Utc;
        }

        UnknownTimeZones[key] = timeZone;
        await WarnAsync(nodeContext, subscription,
            $"Notification '{subscription.Name ?? subscription.RtId.ToString()}' for recipient {recipientLabel}: time zone '{timeZone}' is unknown, dates are shown in UTC");
        return TimeZoneInfo.Utc;
    }
}
