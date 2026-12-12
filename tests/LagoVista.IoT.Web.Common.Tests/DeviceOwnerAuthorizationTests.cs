using LagoVista.AspNetCore.Identity.Managers;
using LagoVista.IoT.Web.Common.Attributes;
using LagoVista.UserAdmin.Models.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class DeviceOwnerAuthorizationTests
    {
        [DataTestMethod]
        [DataRow("missing", false)]
        [DataRow("human", false)]
        [DataRow("unauthenticated", false)]
        [DataRow("duplicate", false)]
        [DataRow("conflicting", false)]
        [DataRow("secondary", false)]
        [DataRow("owner", true)]
        [DataRow("anonymous-pin", true)]
        public async Task FilterPreventsActionExecutionUnlessAuthenticatedDeviceOwner(string scenario, bool allowed)
        {
            var identity = new ClaimsIdentity(scenario == "unauthenticated" ? null : "test");
            if (scenario != "missing" && scenario != "secondary")
                identity.AddClaim(new Claim(ClaimsFactory.Logintype, scenario == "human" ? nameof(AppUser) : nameof(DeviceOwnerUser)));
            if (scenario == "duplicate" || scenario == "conflicting")
                identity.AddClaim(new Claim(ClaimsFactory.Logintype, scenario == "conflicting" ? nameof(AppUser) : nameof(DeviceOwnerUser)));
            if (scenario == "anonymous-pin")
                identity.AddClaim(new Claim(ClaimsFactory.Anonymous, "True"));
            var principal = new ClaimsPrincipal(identity);
            if (scenario == "secondary")
                principal.AddIdentity(new ClaimsIdentity(new[] { new Claim(ClaimsFactory.Logintype, nameof(DeviceOwnerUser)) }, "other"));
            var action = new ActionContext(new DefaultHttpContext { User = principal }, new RouteData(), new ActionDescriptor());
            var filters = new List<IFilterMetadata>();
            var controller = new object();
            var context = new ActionExecutingContext(action, filters, new Dictionary<string, object>(), controller);
            var invoked = false;
            await new DeviceOwnerAttribute().OnActionExecutionAsync(context, () =>
            {
                invoked = true;
                return Task.FromResult(new ActionExecutedContext(action, filters, controller));
            });
            Assert.AreEqual(allowed, invoked);
            if (!allowed) Assert.AreEqual(403, ((JsonResult)context.Result).StatusCode);
        }
    }
}
