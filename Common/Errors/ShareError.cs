using System.Net;
using OpenShock.Common.Constants;
using OpenShock.Common.Problems.CustomProblems;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.Common.Errors;

public static class ShareError
{
    public static OpenShockProblem ShareRequestNotFound => new("Share.Request.NotFound", "Share request not found", HttpStatusCode.NotFound);
    public static OpenShockProblem ShareRequestCreateCannotShareWithSelf => new("Share.Request.Create.CannotShareWithSelf", "You cannot share something with yourself", HttpStatusCode.BadRequest);
    public static ShockersNotFoundProblem ShareCreateShockerNotFound(IReadOnlyList<Guid> missingShockers) => new("Share.Request.Create.ShockerNotFound", "One or multiple of the provided shocker's were not found or do not belong to you", missingShockers, HttpStatusCode.NotFound);
    
    public static OpenShockProblem ShareGetNoShares => new("Share.Get.NoShares", "You have no shares with the specified user, or the user doesnt exist", HttpStatusCode.NotFound);
    
    public static OpenShockProblem ShockerShareLimitReached => new("Share.ShockerShareLimitReached", "Shocker has too many shares", HttpStatusCode.Conflict, $"A shocker can be shared with at most {ApiHardLimits.MaxUserSharesPerShocker} users");

    public static OpenShockProblem UserShareNotFound => new("Share.User.NotFound", "One or more user share was not found", HttpStatusCode.NotFound);
}
