﻿using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace OpenShock.API.OAuth;

public static class OAuthUtil
{
    public static ChallengeResult StartOAuth(string provider, OAuthFlow flow)
    {
        var properties = new AuthenticationProperties
        {
            RedirectUri = $"/1/oauth/{provider}/handoff"
        };

        SetOAuthFlow(properties, flow);

        return new ChallengeResult(provider, properties);
    }

    /// <summary>Reads the flow that was started. False when the properties carry none, or one that is not known.</summary>
    public static bool TryGetOAuthFlow(AuthenticationProperties properties, out OAuthFlow flow)
        => Enum.TryParse(properties.GetString(OAuthConstants.ItemKeyFlowType), ignoreCase: true, out flow);

    public static void SetOAuthFlow(AuthenticationProperties properties, OAuthFlow flow)
        => properties.SetString(OAuthConstants.ItemKeyFlowType, flow.ToString());
}
