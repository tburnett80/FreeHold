using System.Security.Claims;
using FreeHold.Core.Managers;

namespace FreeHold.Api.Http;

public static class UserIdentityExtensions
{
    public const string IssuerClaim = "iss";
    public const string SubjectClaim = "sub";

    /// <summary>Reads who is calling from their token. The authorization policy guarantees both claims.</summary>
    public static UserIdentity GetUserIdentity(this ClaimsPrincipal principal) =>
        new(principal.FindFirstValue(IssuerClaim)!, principal.FindFirstValue(SubjectClaim)!);
}
