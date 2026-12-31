using LagoVista.Core;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Models;
using LagoVista.Core.Validation;
using LagoVista.JobManager.Attributes;
using LagoVista.JobManager.Interfaces;
using LagoVista.JobManager.Jobs;
using LagoVista.JobManager.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Controllers
{
    public partial class CollectionReplicationController
    {
        private EntityHeader _scheduledUser;

        internal async Task<string> RunScheduledAsync(bool reconcile, EntityHeader actor, CancellationToken ct)
        {
            if (!Coordinator || !Local) throw new InvalidOperationException("LIVE replication coordinator required.");
            var list = await ListAsync(ct);
            if (!list.Successful) throw new InvalidOperationException(list.ErrorMessage);
            var report = new List<string>();
            var failed = false;
            foreach (var m in CollectionSyncJob.SelectManifests(list.Result, reconcile))
            {
                ct.ThrowIfCancellationRequested();
                var name = m.CollectionName;
                try
                {
                    if (reconcile)
                    {
                        var check = await ReconcileAsync(name, ct);
                        if (!check.Successful) throw new InvalidOperationException(check.ErrorMessage);
                        report.Add($"{name}: DEV-only {check.Result.DevOnly.Length}, LIVE-only {check.Result.LiveOnly.Length}");
                        continue;
                    }
                    _scheduledUser = actor;
                    var preview = await PullAsync(name, ct);
                    if (!preview.Successful) throw new InvalidOperationException(preview.ErrorMessage);
                    var sync = await SyncAsync(name,new SyncConfirmation {
                        ExpectedVersion = preview.Result.ManifestVersion, PreviewToken = preview.Result.PreviewToken
                    },ct);
                    if (!sync.Successful) throw new InvalidOperationException(sync.ErrorMessage);
                    var result = sync.Result.Comparison;
                    report.Add($"{name}: created {result.Created.Count}, updated {result.Updated.Count}, failed {result.Failed.Count}");
                    failed = result.Failed.Count > 0;
                    if (failed) break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    report.Add($"{name}: {ex.Message}");
                    failed = true;
                    if (!reconcile) break;
                }
                finally { _scheduledUser = null; }
            }
            var summary = string.Join(" | ",report);
            if (failed) throw new InvalidOperationException(summary);
            return summary;
        }
    }

    public abstract class ReplicationJobBase : JobBase
    {
        private readonly CollectionReplicationController coordinator;
        private readonly ISystemUsers users;
        protected abstract bool Reconcile { get; }
        protected ReplicationJobBase(CollectionReplicationController coordinator, ISystemUsers users,
            INotificationPublisher publisher, IJobExecutionNotificationSink sink) : base(publisher,sink)
        {
            this.coordinator = coordinator;
            this.users = users;
        }
        protected override async Task<InvokeResult> ExecuteInternalAsync(JobExecutionContext context, CancellationToken cancellationToken)
        {
            var summary = await coordinator.RunScheduledAsync(Reconcile, users.HostUser, cancellationToken);
            await CompleteAsync(context.ExecutionId,summary,cancellationToken);
            return InvokeResult.Success;
        }
        protected override Task OnFailedAsync(JobExecutionContext context,string errorMessage,CancellationToken cancellationToken)
            => FailAsync(context.ExecutionId,errorMessage,cancellationToken);
    }

    [LagoVistaJob("dev2live.replication-sync","DEV to LIVE Collection Sync","Incremental signed pull every 15 minutes on the LIVE coordinator.","Replication")]
    public sealed class CollectionSyncJob : ReplicationJobBase
    {
        public CollectionSyncJob(CollectionReplicationController coordinator, ISystemUsers users,
            INotificationPublisher publisher, IJobExecutionNotificationSink sink) : base(coordinator,users,publisher,sink) {}
        protected override bool Reconcile => false;
        public static IEnumerable<CollectionReplicationManifest> SelectManifests(IEnumerable<CollectionReplicationManifest> manifests,bool reconcile)
            => manifests.Where(m=>m.Enabled && (reconcile || m.AutoSyncEnabled))
                .OrderBy(m=>m.SyncOrder).ThenBy(m=>m.CollectionName,StringComparer.Ordinal);
    }

    [LagoVistaJob("dev2live.replication-reconcile","DEV to LIVE Collection Reconciliation","Daily read-only identity reconciliation on the LIVE coordinator.","Replication")]
    public sealed class CollectionReconcileJob : ReplicationJobBase
    {
        public CollectionReconcileJob(CollectionReplicationController coordinator, ISystemUsers users,
            INotificationPublisher publisher, IJobExecutionNotificationSink sink) : base(coordinator,users,publisher,sink) {}
        protected override bool Reconcile => true;

    }
}
