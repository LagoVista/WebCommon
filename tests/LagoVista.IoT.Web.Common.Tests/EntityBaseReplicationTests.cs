using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders;
using LagoVista.Core.Attributes;
using LagoVista.Core.Models;
using LagoVista.IoT.Web.Common.Controllers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class EntityBaseReplicationTests
    {
        private const string Dev = "C8AD4589F26842E7A1AEFBAEFC979C9B";
        private const string Live = "AA2C0000000000000000000000000001";
        private const string Id = "6F21F18DC93B4A12B6857CCBBCC6A627";
        private const string Type = "AgentToolBoxFixture";
        private const string Scope = "entity-base:" + Type;
        private static EntityHeader Owner => EntityHeader.Create(Live, "LIVE");
        private static EntityHeader User => EntityHeader.Create(Id, "Operator");

        [PlatformDefinition]
        private class AgentToolBoxFixture : EntityBase { }
        [PlatformDefinition]
        private class ProtectedFixture : EntityBase { public string LlmApiKey { get; set; } }
        private class UserOwnedFixture : EntityBase { }

        private static EntityBaseReplicationProvider Provider() => new EntityBaseReplicationProvider(
            new MongoDocumentStorageConnectionSettings { DatabaseName = "test" }, null, new DocumentCollectionNameResolver());

        private static BsonDocument Row(string owner, bool visible, string text = "instructions") =>
            new BsonDocument("_id", Id).Add("EntityType", Type)
                .Add("OwnerOrganization", new BsonDocument("Id", owner))
                .Add("IsPublic", visible).Add("PublicPromotedBy", new BsonDocument("Id", owner))
                .Add("PublicPromotionDate", "2026-05-03").Add("Name", "Tools").Add("Key", "tools")
                .Add("Instructions", new BsonArray { text }).Add("LastUpdatedDate", visible ? "2026-05-01T12:00:00Z" : "2026-05-03T12:00:00Z")
                .Add("CreatedBy", new BsonDocument("Id", owner)).Add("CreationDate", "2026-01-01T00:00:00Z")
                .Add("AuditHistory", new BsonArray { "local history" }).Add("Revision", 4).Add("ETag", owner)
                .Add("IsDeleted", false);

        [TestMethod]
        public void PlatformTypesAreDiscoveredWithoutTypeSpecificRegistration()
        {
            var provider = Provider();
            Assert.IsTrue(provider.Handles(Scope));
            Assert.IsFalse(provider.Handles("entity-base:" + nameof(UserOwnedFixture)));
            Assert.IsFalse(provider.Handles("entity-base:" + nameof(ProtectedFixture)));
            Assert.IsFalse(provider.Handles("entity-base:UnregisteredType"));
            Assert.IsFalse(provider.Handles("product-catalog:fixture"));
            var filter = EntityBaseReplicationProvider.ScopeFilter(Type, Live);
            Assert.AreEqual(Live, filter["OwnerOrganization.Id"].AsString);
            Assert.AreEqual(Type, filter["EntityType"].AsString);
            Assert.AreEqual(true, filter["IsDeleted"]["$ne"].AsBoolean);
        }

        [TestMethod]
        public async Task VisibilityAndAuditDifferencesAreUnchangedEvenWhenLiveIsNewer()
        {
            var source = EntityBaseReplicationProvider.Envelope(Row(Dev, true), Dev);
            var local = EntityBaseReplicationProvider.Envelope(Row(Live, false), Live);
            Assert.IsFalse(source["Payload"].AsBsonDocument.Contains("IsPublic"));
            Assert.IsFalse(source["Payload"].AsBsonDocument.Contains("AuditHistory"));
            var preview = await CollectionReplicationController.CompareAsync(
                new CollectionReplicationManifest { CollectionName = Scope, Enabled = true },
                new[] { source }, new[] { local }, CancellationToken.None, Live, Dev, Provider());
            CollectionAssert.AreEqual(new[] { Id }, preview.Comparison.Unchanged.ToArray());
            Assert.AreEqual(0, preview.Comparison.Updated.Count);
            Assert.AreEqual(0, preview.PotentialConflicts.Length);
        }

        [DataTestMethod]
        [DataRow("Value")]
        [DataRow("value")]
        public async Task LegacyIconWrapperIsEquivalentToCanonicalString(string wrapperKey)
        {
            var source = EntityBaseReplicationProvider.Envelope(
                Row(Dev, true).Add("Icon", new BsonDocument(wrapperKey, "icon-ae-direction")), Dev);
            var local = EntityBaseReplicationProvider.Envelope(
                Row(Live, false).Add("Icon", "icon-ae-direction"), Live);
            Assert.AreEqual("icon-ae-direction", source["Payload"]["Icon"].AsString);
            var manifest = new CollectionReplicationManifest { CollectionName = Scope, Enabled = true };
            var preview = await CollectionReplicationController.CompareAsync(
                manifest, new[] { source }, new[] { local }, CancellationToken.None, Live, Dev, Provider());
            CollectionAssert.AreEqual(new[] { Id }, preview.Comparison.Unchanged.ToArray());
            Assert.AreEqual(0, preview.PotentialConflicts.Length);
            var changed = EntityBaseReplicationProvider.Envelope(
                Row(Dev, true).Add("Icon", new BsonDocument(wrapperKey, "icon-fo-gears-2")), Dev);
            var changedPreview = await CollectionReplicationController.CompareAsync(
                manifest, new[] { changed }, new[] { local }, CancellationToken.None, Live, Dev, Provider());
            CollectionAssert.AreEqual(new[] { Id }, changedPreview.Comparison.Updated.ToArray());
            CollectionAssert.AreEqual(new[] { Id }, changedPreview.PotentialConflicts);
            var next = EntityBaseReplicationProvider.BuildDocument(changed, Row(Live, false), Owner, User, "test", "now");
            Assert.AreEqual("icon-fo-gears-2", next["Icon"].AsString);
            Assert.IsFalse(next["IsPublic"].AsBoolean);
        }

        [TestMethod]
        public void UpdatePreservesVisibilityPromotionOwnershipAuditAndIdentity()
        {
            var source = EntityBaseReplicationProvider.Envelope(Row(Dev, true, "new business text"), Dev);
            var current = Row(Live, false).Add("OwnerUser", new BsonDocument("Id", Live)).Add("RatingsCount", 3);
            var next = EntityBaseReplicationProvider.BuildDocument(source, current, Owner, User, "test", "2026-12-27T13:30:00Z");
            Assert.AreEqual(Id, next["_id"].AsString);
            Assert.AreEqual(Live, next["OwnerOrganization"]["Id"].AsString);
            Assert.AreEqual(Live, next["OwnerUser"]["Id"].AsString);
            Assert.IsFalse(next["IsPublic"].AsBoolean);
            Assert.AreEqual(current["PublicPromotionDate"], next["PublicPromotionDate"]);
            Assert.AreEqual(current["PublicPromotedBy"], next["PublicPromotedBy"]);
            Assert.AreEqual(current["AuditHistory"], next["AuditHistory"]);
            Assert.AreEqual(current["CreationDate"], next["CreationDate"]);
            Assert.AreEqual(3, next["RatingsCount"].AsInt32);
            Assert.AreEqual(5, next["Revision"].AsInt32);
            Assert.AreEqual("new business text", next["Instructions"][0].AsString);
            Assert.AreNotEqual(current["ETag"], next["ETag"]);
            Assert.AreEqual(source["Payload"], EntityBaseReplicationProvider.Envelope(next, Live)["Payload"]);
            // An already public destination stays public too.
            var published = EntityBaseReplicationProvider.BuildDocument(source, Row(Live, true), Owner, User, "test", "now");
            Assert.IsTrue(published["IsPublic"].AsBoolean);
        }

        [TestMethod]
        public void NewEntityPreservesIdButStartsPrivateUnderLiveOwner()
        {
            var source = EntityBaseReplicationProvider.Envelope(Row(Dev, true), Dev);
            var next = EntityBaseReplicationProvider.BuildDocument(source, null, Owner, User, "test", "2026-12-27T13:30:00Z");
            Assert.AreEqual(Id, next["_id"].AsString);
            Assert.AreEqual(Type, next["EntityType"].AsString);
            Assert.AreEqual(Live, next["OwnerOrganization"]["Id"].AsString);
            Assert.IsFalse(next["IsPublic"].AsBoolean);
            Assert.IsFalse(next.Contains("PublicPromotedBy"));
            Assert.AreEqual(source["Payload"], EntityBaseReplicationProvider.Envelope(next, Live)["Payload"]);
        }

        [TestMethod]
        public void CredentialBearingPayloadsCannotBeExportedOrApplied()
        {
            var row = Row(Dev, true).Add("Settings", new BsonDocument("ApiKey", "fixture-only"));
            Assert.ThrowsException<InvalidOperationException>(() => EntityBaseReplicationProvider.Envelope(row, Dev));
            var source = EntityBaseReplicationProvider.Envelope(Row(Dev, true), Dev);
            source["Payload"].AsBsonDocument["IsPublic"] = true;
            Assert.ThrowsException<InvalidOperationException>(() =>
                EntityBaseReplicationProvider.BuildDocument(source, Row(Live, false), Owner, User, "test", "now"));
        }
    }
}
