namespace OpenShock.API.OAuth;

/// <summary>
/// One entry of GitHub's GET /user/emails response.
/// </summary>
public sealed record GitHubUserEmail(string Email, bool Primary, bool Verified);
