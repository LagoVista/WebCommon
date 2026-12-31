using Microsoft.Extensions.Configuration;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Security;
using System.Net.Http;
using JsonConvert = Newtonsoft.Json.JsonConvert;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage.StorageProviders.File;
using MongoDB.Bson.Serialization;
using LagoVista.Core;
using LagoVista.Core.Models;
using LagoVista.Core.Validation;
using LagoVista.IoT.Web.Common.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Controllers
{
    [ApiController, RequireSignedRequest]
    public sealed partial class CollectionReplicationExportController : ControllerBase
    {
        [HttpGet("api/collection-replication/export/{collection}")]
        public async Task<IActionResult> ExportAsync(string collection, [FromServices] IConfiguration config,
            [FromServices] IWebHostEnvironment env, [FromServices] ISignedRequestPublicKeySetStore keys,
            [FromServices] ICollectionReplicationExportManager manager, CancellationToken ct,
            [FromQuery] DateTimeOffset? since = null, [FromQuery] string[] recordIds = null)
        {
            var section = config.GetSection("DefinitionRelease");
            var owner = section["DevOrganizationId"];
            if (!(String.Equals(env.EnvironmentName,"DEV",StringComparison.OrdinalIgnoreCase) ||
                String.Equals(env.EnvironmentName,"Development",StringComparison.OrdinalIgnoreCase)) ||
                !String.Equals(section["Mode"],"Exporter",StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(owner,"N",out var id) || id == Guid.Empty ||
                (collection != "_inventory" && !manager.IsEligible(collection)) ||
                !Authorized(keys,section,Request.Headers[SignedRequestHeaders.AppKey].ToString(),
                    Request.Headers[SignedRequestHeaders.SigningKeyId].ToString(),Request.Headers[SignedRequestHeaders.SignatureAlgorithm].ToString()))
                return StatusCode(403);
            try { return Ok(await manager.ExportAsync(collection,since,recordIds,ct)); }
            catch (UnauthorizedAccessException) { return StatusCode(403); }
            catch (ReplicationExportConflictException ex) { return StatusCode(409,ex.Message); }
        }
        // Signed peer only: the key is not an authority. Resolve it from the tracked source record
        // and its committed revision metadata before touching the fixed organization's bucket.
        [HttpGet("api/collection-replication/media-object/{resourceId}")]
        public async Task<IActionResult> MediaObjectAsync(string resourceId,[FromQuery] string key,[FromQuery] bool fingerprintOnly,
            [FromServices] IConfiguration config,[FromServices] IWebHostEnvironment env,
            [FromServices] ISignedRequestPublicKeySetStore keys, [FromServices] ICollectionReplicationExportManager manager, CancellationToken ct,
            [FromQuery] string scope="tracked-entity-base:MediaResource")
        {
            var section=config.GetSection("DefinitionRelease");
            var owner=section["DevOrganizationId"];
            if (!(String.Equals(env.EnvironmentName,"DEV",StringComparison.OrdinalIgnoreCase) ||
                String.Equals(env.EnvironmentName,"Development",StringComparison.OrdinalIgnoreCase)) ||
                !String.Equals(section["Mode"],"Exporter",StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(owner,"N",out var orgId) || orgId==Guid.Empty ||
                !Authorized(keys,section,Request.Headers[SignedRequestHeaders.AppKey].ToString(),
                    Request.Headers[SignedRequestHeaders.SigningKeyId].ToString(),Request.Headers[SignedRequestHeaders.SignatureAlgorithm].ToString()))
                return StatusCode(403);
            if (String.IsNullOrWhiteSpace(resourceId) || String.IsNullOrWhiteSpace(key)) return BadRequest();
            try
            {
                var read=await manager.ReadMediaObjectAsync(resourceId,key,scope,ct);
                if (read==null) return NotFound();
                if (fingerprintOnly) return Ok(read.Fingerprint);
                Response.Headers["X-Replication-SHA256"]=read.Fingerprint.Sha256;
                return File(read.Bytes,String.IsNullOrWhiteSpace(read.Fingerprint.ContentType) ? "application/octet-stream" : read.Fingerprint.ContentType);
            }
            catch (UnauthorizedAccessException) { return StatusCode(403); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (MediaSourceVerificationException ex)
            {
                Response.Headers["X-Replication-Error"]=ex.Code;
                return StatusCode(409,ex.Message);
            }
            catch (Exception)
            {
                Response.Headers["X-Replication-Error"]="source-error";
                return StatusCode(409,"Source media object could not be exported.");
            }
        }
        [HttpGet("api/collection-replication/identity-inventory/{collection}")]
        public async Task<IActionResult> IdentityInventoryAsync(string collection,[FromServices] IConfiguration config,
            [FromServices] IWebHostEnvironment env,[FromServices] ISignedRequestPublicKeySetStore keys,
            [FromServices] ICollectionReplicationExportManager manager, CancellationToken ct,
            [FromQuery] string[] recordIds=null)
        {
            var section=config.GetSection("DefinitionRelease");
            var owner=section["DevOrganizationId"];
            if (!(String.Equals(env.EnvironmentName,"DEV",StringComparison.OrdinalIgnoreCase) ||
                String.Equals(env.EnvironmentName,"Development",StringComparison.OrdinalIgnoreCase)) ||
                !String.Equals(section["Mode"],"Exporter",StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(owner,"N",out var id) || id==Guid.Empty ||
                !manager.IsEligible(collection) ||
                !Authorized(keys,section,Request.Headers[SignedRequestHeaders.AppKey].ToString(),
                    Request.Headers[SignedRequestHeaders.SigningKeyId].ToString(),Request.Headers[SignedRequestHeaders.SignatureAlgorithm].ToString()))
                return StatusCode(403);
            try
            {
                return Ok(await manager.IdentityInventoryAsync(collection,recordIds,ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return StatusCode(409,"Source identity inventory unavailable."); }
        }
        private static bool Authorized(ISignedRequestPublicKeySetStore keys,IConfiguration section,string appKey,string signingKeyId,string algorithm)
        {
            if (String.IsNullOrWhiteSpace(appKey) ||
                String.IsNullOrWhiteSpace(signingKeyId) ||
                String.IsNullOrWhiteSpace(algorithm)) return false;

            var matches = keys.Current?.Keys?.Where(key => key != null &&
                String.Equals(key.AppKey, appKey, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(key.KeyId, signingKeyId, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(SignedRequestSignatureAlgorithms.Normalize(key.Algorithm),
                    SignedRequestSignatureAlgorithms.Normalize(algorithm), StringComparison.OrdinalIgnoreCase))
                .Take(2).ToList();
            if (matches?.Count != 1) return false;


            return String.Equals(matches[0].SourceEnvironment,"live",StringComparison.OrdinalIgnoreCase) &&
                new[] {"","2"}.Any(suffix=>section["AllowedCallerAppKey"+suffix]==appKey &&
                    String.Equals(section["AllowedCallerEnvironment"+suffix],"live",StringComparison.OrdinalIgnoreCase));
        }
    }
    public sealed class ReplicationExportConflictException : InvalidOperationException
    {
        public ReplicationExportConflictException(string message) : base(message) { }
    }
}