using LagoVista.AspNetCore.Identity.Managers;
using LagoVista.IoT.Web.Common.Attributes;
using LagoVista.IoT.Web.Common.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public sealed class SharedPrivilegeAuthorizationTests
    {
        private sealed class ProbeController : LagoVistaBaseController
        {
            public ProbeController() : base(null, null) { }
            public bool SystemAdmin => IsSysAdmin;
            public bool OrgAdmin => IsOrgAdmin;
            public bool FinanceAdmin => IsFinanceAdmin;
        }

        private static ClaimsPrincipal Principal(string claimType, string scenario)
        {
            var claims = new List<Claim>();
            if (scenario != "missing")
                claims.Add(new Claim(claimType, scenario == "false" ? "False" : scenario == "malformed" ? "maybe" : "True"));
            if (scenario == "conflicting") claims.Add(new Claim(claimType, "False"));
            if (scenario == "duplicate") claims.Add(new Claim(claimType, "True"));
            if (scenario == "visitor") claims.Add(new Claim(ClaimsFactory.IdentityStage, ClaimsFactory.VisitorIdentityStage));
            if (scenario == "provisional") claims.Add(new Claim(ClaimsFactory.IdentityStage, ClaimsFactory.ProvisionalIdentityStage));
            if (scenario == "anonymous") claims.Add(new Claim(ClaimsFactory.Anonymous, "True"));
            if (scenario == "device") claims.Add(new Claim(ClaimsFactory.IsUserDevice, "True"));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, scenario == "unauthenticated" ? null : "test"));
        }

        [TestMethod]
        [DataRow("missing", false)]
        [DataRow("false", false)]
        [DataRow("malformed", false)]
        [DataRow("conflicting", false)]
        [DataRow("duplicate", false)]
        [DataRow("unauthenticated", false)]
        [DataRow("visitor", false)]
        [DataRow("provisional", false)]
        [DataRow("anonymous", false)]
        [DataRow("device", false)]
        [DataRow("true", true)]
        public void BaseControllerRequiresExplicitPrivileges(string scenario, bool expected)
        {
            var controller = new ProbeController();
            foreach (var type in new[] { ClaimsFactory.IsSystemAdmin, ClaimsFactory.IsOrgAdmin, ClaimsFactory.IsFinancceAdmin })
            {
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(type, scenario) } };
                Assert.AreEqual(type == ClaimsFactory.IsSystemAdmin && expected, controller.SystemAdmin);
                Assert.AreEqual(type == ClaimsFactory.IsOrgAdmin && expected, controller.OrgAdmin);
                Assert.AreEqual(type == ClaimsFactory.IsFinancceAdmin && expected, controller.FinanceAdmin);
            }
        }

        [TestMethod]
        [DataRow("missing", false)]
        [DataRow("false", false)]
        [DataRow("malformed", false)]
        [DataRow("conflicting", false)]
        [DataRow("duplicate", false)]
        [DataRow("unauthenticated", false)]
        [DataRow("visitor", false)]
        [DataRow("provisional", false)]
        [DataRow("device", false)]
        [DataRow("true", true)]
        public async Task AdminFiltersPreventActionExecutionBeforeSideEffects(string scenario, bool expected)
        {
            foreach (var (filter, type) in new (ActionFilterAttribute, string)[]
            {
                (new SystemAdminAttribute(), ClaimsFactory.IsSystemAdmin),
                (new FinanceAdminAttribute(), ClaimsFactory.IsFinancceAdmin)
            })
            {
                var controller = new ProbeController();
                var action = new ActionContext(new DefaultHttpContext { User = Principal(type, scenario) }, new RouteData(), new ActionDescriptor());
                var filters = new List<IFilterMetadata> { filter };
                var executing = new ActionExecutingContext(action, filters, new Dictionary<string, object>(), controller);
                var writes = 0;
                await filter.OnActionExecutionAsync(executing, () =>
                {
                    writes++;
                    return Task.FromResult(new ActionExecutedContext(action, filters, controller));
                });
                Assert.AreEqual(expected ? 1 : 0, writes);
                if (!expected)
                {
                    Assert.IsInstanceOfType(executing.Result, typeof(JsonResult));
                    Assert.AreEqual(403, ((JsonResult)executing.Result).StatusCode);
                }
                else Assert.IsNull(executing.Result);
            }
        }
    }
}
