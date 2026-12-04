using System.Text.Json.Serialization;

namespace OpenShock.Common.Models;

[JsonConverter(typeof(JsonStringEnumConverter<SocialPlatform>))]
public enum SocialPlatform
{
    Website,
    Discord,
    X,
    Bluesky,
    Mastodon,
    Twitch,
    YouTube,
    Kick,
    Reddit,
    Instagram,
    TikTok,
    GitHub,
    Telegram,
    FetLife
}

public sealed class UserProfileSocial
{
    public required SocialPlatform Platform { get; init; }

    /// <summary>
    /// An absolute http(s) URL for <see cref="SocialPlatform.Website"/>, otherwise the handle on that platform.
    /// </summary>
    public required string Value { get; init; }
}
