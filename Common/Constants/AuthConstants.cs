namespace OpenShock.Common.Constants;

public static class AuthConstants
{
    public const string UserSessionCookieName = "openShockSession";
    public const string SignupBrowserCookieName = "openShockSignupBrowser";
    public const string SignupBrowserSecureCookieName = "__Host-" + SignupBrowserCookieName;
    public const string UserSessionHeaderName = "OpenShockSession";
    public const string ApiTokenHeaderName = "OpenShockToken";
    public const string HubTokenHeaderName = "DeviceToken";
    public const string PublicShareUnlockHeaderName = "OpenShockPublicShareUnlock";
    public const string AutomationTokenHeaderName = "X-OpenShock-Automation-Token";
    
    public const int GeneratedTokenLength = 32;
    public const int ApiTokenLength = 64;
}
