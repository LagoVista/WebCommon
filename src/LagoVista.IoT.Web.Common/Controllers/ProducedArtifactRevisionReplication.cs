using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using MongoDB.Bson;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace LagoVista.IoT.Web.Common.Controllers
{
    // The domain writer persists exactly these three immutable roles. Only versions
    // explicitly committed in the artifact card or its History are selected.
    public static class ProducedArtifactRevisionReplication
    {
        public static string Bucket(string organizationId) => ("producedartifacts" + organizationId).ToLowerInvariant();

        private static string Str(BsonDocument doc, string name) =>
            doc.GetValue(name, BsonNull.Value).IsString ? doc[name].AsString : null;
        private static string Header(BsonDocument doc, string name) =>
            doc.GetValue(name, BsonNull.Value).IsBsonDocument ? Str(doc[name].AsBsonDocument, "Id") : null;
        private static int Version(BsonDocument doc, string name)
        {
            var value = doc.GetValue(name, BsonNull.Value);
            return value.IsInt32 ? value.AsInt32 : value.IsInt64 && value.AsInt64 <= Int32.MaxValue && value.AsInt64 >= 0
                ? (int)value.AsInt64 : 0;
        }
        private static long? Length(BsonDocument doc)
        {
            var value = doc.GetValue("ContentLength", BsonNull.Value);
            return value.IsInt32 || value.IsInt64 ? value.ToInt64() : (long?)null;
        }
        private static bool Video(string mime) => mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;

        public static MediaRevisionRecord Select(BsonDocument row)
        {
            var result = new MediaRevisionRecord { ResourceId = row["_id"].AsString };
            if (!ProducedArtifactSampleSelection.IsSample(row))
            {
                result.Error = "Record is not a ProducedArtifact sample.";
                return result;
            }
            var mode = Header(row, "ContentStorageMode");
            if (mode == "inline" || mode == "external" || Video(Str(row, "ContentType"))) return result;
            if (mode != "blob")
            {
                result.Error = "Unsupported ProducedArtifact content storage mode.";
                return result;
            }
            var current = Version(row, "CurrentContentVersion");
            if (current <= 0)
            {
                result.Error = "Blob sample has no committed current content version.";
                return result;
            }
            var versions = new Dictionary<int, BsonDocument> { [current] = row };
            var history = row.GetValue("History", BsonNull.Value);
            if (history.IsBsonArray)
            {
                foreach (var entry in history.AsBsonArray)
                {
                    if (!entry.IsBsonDocument) continue;
                    var version = Version(entry.AsBsonDocument, "ContentVersion");
                    if (version <= 0 || version >= current || versions.ContainsKey(version))
                    {
                        result.Error = "Invalid committed ProducedArtifact history version.";
                        return result;
                    }
                    versions.Add(version, entry.AsBsonDocument);
                }
            }
            foreach (var pair in versions.OrderBy(x => x.Key))
            {
                var mime = Str(pair.Value, "ContentType");
                if (Video(mime)) continue;
                var rev = pair.Key.ToString("D10", CultureInfo.InvariantCulture);
                var prefix = result.ResourceId + "." + rev + ".";
                var humanHash = Str(pair.Value, "ContentSha256");
                // The domain writer stores a UTF-16 character count, not the object's byte size.
                result.Objects.Add(new MediaRevisionObject { ResourceId = result.ResourceId, RevisionId = pair.Key.ToString(CultureInfo.InvariantCulture),
                    Key = prefix + "human.artifact", Role = "human", ContentType = mime, ExpectedSha256 = humanHash,
                    ExpectedCharacterCount = Length(pair.Value) });
                result.Objects.Add(new MediaRevisionObject { ResourceId = result.ResourceId, RevisionId = pair.Key.ToString(CultureInfo.InvariantCulture),
                    Key = prefix + "model.json", Role = "model", ContentType = "application/json" });
                result.Objects.Add(new MediaRevisionObject { ResourceId = result.ResourceId, RevisionId = pair.Key.ToString(CultureInfo.InvariantCulture),
                    Key = prefix + "embedding.txt", Role = "embedding", ContentType = "text/plain" });
            }
            return result;
        }

        public static MediaRevisionObject Resolve(BsonDocument row, string key)
        {
            var selected = Select(row);
            return selected.Error == null ? selected.Objects.SingleOrDefault(x => x.Key == key) : null;
        }
    }
}
