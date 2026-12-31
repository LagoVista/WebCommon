using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Models;
using LagoVista.Core.Security;
using LagoVista.Core.Validation;
using LagoVista.IoT.Web.Common.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JsonConvert = Newtonsoft.Json.JsonConvert;

namespace LagoVista.IoT.Web.Common.Controllers
{
    // Reconciliation is deliberately independent of the date-selected record transfer.
    // null ids means the entire approved scope; an empty array means no identities.
    public interface ICollectionReplicationInventoryProvider
    {
        Task<ReplicationIdentity[]> InventoryAsync(string scope, EntityHeader organization,
            string[] ids, bool source, CancellationToken ct);
    }

    public sealed class ReplicationIdentity
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Key { get; set; }
        public string LastUpdatedDate { get; set; }
        public string Kind { get; set; }
        public string ReviewUrl { get; set; }
        public string DeleteUrl { get; set; }
    }

    public sealed class ReplicationIdentityBatch
    {
        public string Collection { get; set; }
        public string Owner { get; set; }
        public int? Count { get; set; }
        public DateTimeOffset? SourceTimestamp { get; set; }
        public ReplicationIdentity[] Records { get; set; }
    }

    public sealed class ReplicationReconciliationPreview
    {
        public string Collection { get; set; }
        public string ManifestVersion { get; set; }
        public string PreviewToken { get; set; }
        public DateTimeOffset SourceTimestamp { get; set; }
        public int DevRecordCount { get; set; }
        public int LiveRecordCount { get; set; }
        public ReplicationIdentity[] DevOnly { get; set; }
        public ReplicationIdentity[] LiveOnly { get; set; }
        public bool IdentityParity { get; set; }
        public string ScopeNotice { get; set; }
    }

    public sealed class ReplicationRemediationInput
    {
        public string RecordId { get; set; }
        public string ExpectedVersion { get; set; }
        public string PreviewToken { get; set; }
    }

}