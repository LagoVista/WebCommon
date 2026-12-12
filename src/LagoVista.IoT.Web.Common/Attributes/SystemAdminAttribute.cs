using LagoVista.AspNetCore.Identity.Managers;
using LagoVista.Core.Validation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace LagoVista.IoT.Web.Common.Attributes
{
    public class SystemAdminAttribute : ActionFilterAttribute
    {
        public override void OnActionExecuting(ActionExecutingContext context)
        {
            base.OnActionExecuting(context);

            if (!ClaimsFactory.HasPrivilegeClaim(context.HttpContext.User, ClaimsFactory.IsSystemAdmin))
            {
                var result = new InvokeResult();
                result.Errors.Add(new ErrorMessage("Action Requires System Admin Role"));
                context.Result = new JsonResult(result) { StatusCode = 403 };
            }
        }
    }
}
