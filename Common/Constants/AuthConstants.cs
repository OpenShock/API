namespace OpenShock.Common.Constants;

public static class AuthConstants
{
    public const string UserSessionCookieName = "openShockSession";
    public const string ActivationResendCookieName = "openShockActivationResend";
    public const string SignupBrowserCookieName = "openShockSignupBrowser";
    public const string SignupBrowserSecureCookieName = "__Host-openShockSignupBrowser";
    public const string UserSessionHeaderName = "OpenShockSession";
    public const string ApiTokenHeaderName = "OpenShockToken";
    public const string HubTokenHeaderName = "DeviceToken";
    public const string AutomationTokenHeaderName = "X-OpenShock-Automation-Token";
    
    public const int GeneratedTokenLength = 32;

    /// <summary>Digits in the code mailed to activate a signup.</summary>
    public const int ActivationCodeLength = 6;

    /// <summary>Wrong codes a signup may enter before the mailed code stops working and a new one must be requested.</summary>
    public const int ActivationCodeMaxAttempts = 5;
    public const int ApiTokenLength = 64;
}
