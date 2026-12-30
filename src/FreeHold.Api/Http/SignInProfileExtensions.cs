using System.Security.Claims;
using FreeHold.Core.Managers;

namespace FreeHold.Api.Http;

public static class SignInProfileExtensions
{
    /// <summary>The standard OpenID Connect claims that say who a token belongs to. All but identity are optional.</summary>
    public static SignInProfile GetSignInProfile(this ClaimsPrincipal principal) =>
        new(
            principal.GetUserIdentity(),
            principal.FindFirstValue("name") ?? principal.FindFirstValue("preferred_username"),
            principal.FindFirstValue("email"),
            string.Equals(principal.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase));
}
