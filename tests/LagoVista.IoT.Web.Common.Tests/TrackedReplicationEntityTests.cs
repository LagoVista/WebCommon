using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core.Models;
using LagoVista.IoT.Web.Common.Controllers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using System;
using System.Linq;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class TrackedReplicationEntityTests
    {
        private const string Organization = "C8AD4589F26842E7A1AEFBAEFC979C9B";
        private const string Image = "6F21F18DC93B4A12B6857CCBBCC6A627";
        private const string Library = "AA2C0000000000000000000000000001";
        private const string Other = "AA2C0000000000000000000000000002";
        private static BsonDocument Header(string id) => new BsonDocument("Id", id);

        [TestMethod]
        public void AttachmentRegistrationDeduplicatesAndDoesNotTreatArbitraryIdsAsMedia()
        {
            var root = new BsonDocument("AvatarImage", Header(Image))
                .Add("EditorialImages", new BsonArray { Header(Image), Header(Other) })
                .Add("Department", Header(Library))
                .Add("Nested", new BsonDocument("SomeReference", Header(Image).Add("EntityType", "MediaResource")));
            CollectionAssert.AreEquivalent(new[] { Image, Other }, MediaAttachmentReferences.Ids(root));
        }

        private sealed class FutureAttachmentFixture
        {
            public ImageEntityHeader NewlyAddedBanner { get; set; }
            public EntityHeader NotMedia { get; set; }
        }

        [TestMethod]
        public void NewTypedAttachmentDoesNotRequireAFieldNameRegistration()
        {
            var document = new BsonDocument("NewlyAddedBanner", Header(Image)).Add("NotMedia", Header(Other));
            CollectionAssert.AreEqual(new[] { Image }, MediaAttachmentReferences.Ids(document, typeof(FutureAttachmentFixture)));
        }

        [TestMethod]
        public void MediaAndLibraryAreIndependentLogicalTrackingIdentities()
        {
            var media = TrackedReplicationEntities.Identity(Organization, "EntityBase", "MediaResource", Image);
            var library = TrackedReplicationEntities.Identity(Organization, "EntityBase", "MediaLibrary", Image);
            Assert.AreNotEqual(media, library);
            Assert.AreNotEqual(media, TrackedReplicationEntities.Identity(Other, "EntityBase", "MediaResource", Image));
            Assert.AreNotEqual(media, TrackedReplicationEntities.Identity(Organization, "SQLServer", "MediaResource", Image));
            Assert.IsTrue(EntityBaseReplicationProvider.IsTracked("tracked-entity-base:MediaResource"));
            Assert.IsTrue(EntityBaseReplicationProvider.IsTracked("tracked-entity-base:MediaLibrary"));
            Assert.IsFalse(EntityBaseReplicationProvider.IsTracked("entity-base:MediaResource"));
        }

        [TestMethod]
        public void TrackingSelectionUsesScopedHalfOpenDateWindow()
        {
            var since = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var until = since.AddHours(1);
            var filter = TrackedReplicationEntities.Selection(Organization, "EntityBase", "MediaResource", since, until, new[] { Image });
            Assert.AreEqual(Organization, filter["OrganizationId"].AsString);
            Assert.AreEqual("EntityBase", filter["RecordType"].AsString);
            Assert.AreEqual("MediaResource", filter["CollectionName"].AsString);
            Assert.AreEqual(since.UtcDateTime, filter["LastUpdatedDate"]["$gte"].ToUniversalTime());
            Assert.AreEqual(until.UtcDateTime, filter["LastUpdatedDate"]["$lt"].ToUniversalTime());
            Assert.AreEqual(Image, filter["RecordId"]["$in"][0].AsString);
        }

        [TestMethod]
        public void NewlyTrackedOldMediaUsesTrackingDateWithoutChangingPayloadDate()
        {
            var row = new BsonDocument("_id", Image).Add("EntityType","MediaResource")
                .Add("OwnerOrganization",Header(Organization))
                .Add("LastUpdatedDate","2025-01-01T00:00:00Z")
                .Add("MediaLibrary", Header(Library));
            var date = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
            var selected = EntityBaseReplicationProvider.TrackedEnvelope(row, Organization, new BsonDateTime(date.UtcDateTime));
            Assert.AreEqual(date, DateDrivenReplication.Timestamp(selected));
            Assert.AreEqual("2025-01-01T00:00:00Z", selected["Payload"]["LastUpdatedDate"].AsString);
            Assert.AreEqual(Library, selected["Payload"]["MediaLibrary"]["Id"].AsString);
            Assert.AreEqual(row, selected["Payload"].AsBsonDocument);
        }
    }
}
