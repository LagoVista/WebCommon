using LagoVista.Core.Interfaces;
using LagoVista.Core.Validation;
using LagoVista.IoT.Logging.Loggers;
using LagoVista.IoT.Web.Common.Attributes;
using LagoVista.UserAdmin.Managers;
using LagoVista.UserAdmin.Models.Orgs;
using LagoVista.UserAdmin.Models.Users;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Controllers
{
    [Authorize]
    [ConfirmedUser]
    [SystemAdmin]
    public sealed class ConnectionProviderController : LagoVistaBaseController
    {
        private readonly ConnectionProviderManager manager;
        private readonly IAppConfig config;

        public ConnectionProviderController(ConnectionProviderManager manager, IAppConfig config,
            UserManager<AppUser> userManager, IAdminLogger logger) : base(userManager, logger)
        {
            this.manager = manager;
            this.config = config;
        }

        private bool IsSystemOwner() => !String.IsNullOrWhiteSpace(config.SystemOwnerOrg?.Id) &&
            String.Equals(OrgEntityHeader?.Id, config.SystemOwnerOrg.Id, StringComparison.OrdinalIgnoreCase);

        [HttpGet("/api/platform/connection-providers")]
        public async Task<ActionResult<InvokeResult<List<ConnectionProviderSummary>>>> ListAsync()
        {
            if (!IsSystemOwner()) return Forbid();
            return InvokeResult<List<ConnectionProviderSummary>>.Create(await manager.ListAsync());
        }

        [HttpGet("/api/platform/connection-providers/types")]
        public ActionResult<InvokeResult<List<ConnectionProviderType>>> ListConnectorTypes()
        {
            if (!IsSystemOwner()) return Forbid();
            return InvokeResult<List<ConnectionProviderType>>.Create(manager.ListConnectorTypes());
        }

        [HttpPut("/api/platform/connection-providers")]
        public async Task<ActionResult<InvokeResult<ConnectionProviderSummary>>> SaveAsync([FromBody] ConnectionProviderInput input)
        {
            if (!IsSystemOwner()) return Forbid();
            return await manager.SaveAsync(input, UserEntityHeader);
        }

        [HttpPost("/api/platform/connection-providers/{id}/credential")]
        public async Task<ActionResult<InvokeResult>> RotateAsync(string id, [FromBody] ConnectionProviderCredentialInput input)
        {
            if (!IsSystemOwner()) return Forbid();
            // Never echo the input or expose secure-storage diagnostics.
            return await manager.RotateAsync(id, input?.Secret, UserEntityHeader);
        }

        [HttpPost("/api/platform/connection-providers/{id}/test")]
        public async Task<ActionResult<InvokeResult>> TestAsync(string id, CancellationToken ct)
        {
            if (!IsSystemOwner()) return Forbid();
            return await manager.TestAsync(id, ct);
        }
    }
}
