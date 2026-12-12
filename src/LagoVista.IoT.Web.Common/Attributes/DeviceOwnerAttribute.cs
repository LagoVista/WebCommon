using LagoVista.AspNetCore.Identity.Managers;
using LagoVista.Core.Validation;
using LagoVista.UserAdmin.Models.Users;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Linq;
using System.Security.Claims;

namespace LagoVista.IoT.Web.Common.Attributes
{
    public class DeviceOwnerAttribute : ActionFilterAttribute
    {
        public override void OnActionExecuting(ActionExecutingContext context)
        {
            var principal = context.HttpContext.User;
            var claims = principal?.FindAll(ClaimsFactory.Logintype).ToArray();
            if (principal?.Identity is ClaimsIdentity identity && identity.IsAuthenticated &&
                claims?.Length == 1 && identity.Claims.Contains(claims[0]) &&
                claims[0].Value == nameof(DeviceOwnerUser))
                return;

            context.Result = new JsonResult(InvokeResult.FromError("Requires device owner user login")) { StatusCode = 403 };
        }
    }
}
