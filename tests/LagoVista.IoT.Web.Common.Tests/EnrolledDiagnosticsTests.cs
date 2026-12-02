using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using LagoVista.Core.Validation;
using LagoVista.IoT.Logging.Loggers;
using LagoVista.IoT.Logging.Models;
using LagoVista.IoT.Web.Common.Controllers;
using LagoVista.Web.Common.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class EnrolledDiagnosticsTests
    {
        [TestMethod]
        public async Task ScopedWriteUsesVerifiedIdentityAndFreshRecordWithoutGrantingGlobalReads()
        {
            var store = new Mock<IApplicationErrorRepository>(MockBehavior.Strict);
            LogRecord written = null;
            store.Setup(x => x.WriteErrorAsync(It.IsAny<LogRecord>(), It.IsAny<CancellationToken>()))
                .Callback<LogRecord, CancellationToken>((record, _) => written = record)
                .Returns(Task.CompletedTask);
            var controller = Controller(store, "org-a");
            var input = new LogRecord { ActivityId = "execution-a", Message = "Compiler failed.", ErrorCode = "compile_failed", Application = "untrusted", HostId = "untrusted", StackTrace = "untrusted" };
            input.Parameters["organizationId"] = "other";
            var result = await controller.WriteEnrolledErrorAsync("org-a", input);
            Assert.IsInstanceOfType(result.Result, typeof(OkObjectResult));
            Assert.IsNotNull(written);
            Assert.AreNotEqual(input.Id, written.Id);
            Assert.AreEqual("APTIX Forge", written.Application);
            Assert.AreEqual("server-a", written.HostId);
            Assert.AreEqual("org-a", written.Parameters["organizationId"]);
            Assert.AreEqual("execution-a", written.ActivityId);
            Assert.IsNull(written.StackTrace);
            var actions = typeof(ServiceDiagnosticsController).GetMethods().Where(m => m.IsDefined(typeof(AllowEnrolledMachineAttribute), true)).ToArray();
            Assert.AreEqual(1, actions.Length);
            Assert.AreEqual(nameof(ServiceDiagnosticsController.WriteEnrolledErrorAsync), actions[0].Name);
            Assert.IsTrue(actions[0].GetCustomAttributes(typeof(HttpPostAttribute), true).Cast<HttpPostAttribute>().Single().Template.Contains("{organizationId}"));
        }

        [TestMethod]
        public async Task ScopedWriteRejectsUnverifiedOrCrossOrganizationCaller()
        {
            var store = new Mock<IApplicationErrorRepository>(MockBehavior.Strict);
            var input = new LogRecord { ActivityId = "execution-a", Message = "Compiler failed." };
            Assert.IsInstanceOfType((await Controller(store, "org-b").WriteEnrolledErrorAsync("org-a", input)).Result, typeof(ForbidResult));
            Assert.IsInstanceOfType((await Controller(store, null).WriteEnrolledErrorAsync("org-a", input)).Result, typeof(ForbidResult));
            store.VerifyNoOtherCalls();
        }

        private static ServiceDiagnosticsController Controller(Mock<IApplicationErrorRepository> store, string org)
        {
            var user = org == null ? new ClaimsPrincipal(new ClaimsIdentity()) : new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(SignedMachineAuthentication.OrganizationClaim, org),
                new Claim(SignedMachineAuthentication.MachineClaim, "server-a")
            }, SignedMachineAuthentication.Scheme));
            return new ServiceDiagnosticsController(store.Object) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } } };
        }
    }
}
