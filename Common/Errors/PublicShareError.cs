using System.Net;
using OpenShock.Common.Constants;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.Common.Errors;

public static class PublicShareError
{
    public static OpenShockProblem PublicShareNotFound => new("ShareLink.NotFound", "Public share not found", HttpStatusCode.NotFound);
    
    // Add shocker errors
    public static OpenShockProblem ShockerAlreadyInPublicShare => new("ShareLink.ShockerAlreadyInShareLink", "Shocker already exists in public share", HttpStatusCode.Conflict);
    
    // Remove shocker errors
    public static OpenShockProblem ShockerNotInPublicShare => new("ShareLink.ShockerNotInShareLink", "Shocker does not exist in public share", HttpStatusCode.NotFound);
    
    // Create share errors
    public static OpenShockProblem PublicShareExpiryDateInPast => new("ShareLink.ExpiryDateInPast", "Expiry date cannot be in the past", HttpStatusCode.BadRequest);
    public static OpenShockProblem SlugInvalid => new("ShareLink.SlugInvalid", "Invalid public share slug", HttpStatusCode.BadRequest, $"Slugs must be {ApiHardLimits.PublicShareSlugMinLength}-{ApiHardLimits.PublicShareSlugMaxLength} characters of lowercase letters, digits and single hyphens, and cannot start or end with a hyphen");
    public static OpenShockProblem SlugTaken => new("ShareLink.SlugTaken", "You already have a public share with this slug", HttpStatusCode.Conflict);
    // Password errors
    public static OpenShockProblem NotPasswordProtected => new("ShareLink.NotPasswordProtected", "This public share has no password", HttpStatusCode.BadRequest);
    public static OpenShockProblem PasswordIncorrect => new("ShareLink.PasswordIncorrect", "Incorrect password", HttpStatusCode.Unauthorized);
    public static OpenShockProblem TooManyPasswordAttempts => new("ShareLink.TooManyPasswordAttempts", "Too many incorrect passwords", HttpStatusCode.TooManyRequests, "Too many incorrect passwords were entered for this public share. Try again later.");

    public static OpenShockProblem TooManyPublicShares => new("ShareLink.TooManyShareLinks", "You have too many public shares", HttpStatusCode.Conflict, $"You have reached the maximum number of public shares ({ApiHardLimits.MaxPublicSharesPerUser})");
}
