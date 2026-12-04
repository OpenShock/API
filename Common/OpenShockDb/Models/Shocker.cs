namespace OpenShock.Common.OpenShockDb;

public sealed class Shocker
{
    public Guid Id { get; init; }

    public required string Name { get; set; }

    public required ShockerModelType Model { get; set; }

    public required ushort RfId { get; set; }

    public required Guid DeviceId { get; set; }

    public bool IsPaused { get; set; }

    public bool AllowShock { get; set; } = true;

    public bool AllowVibrate { get; set; } = true;

    public bool AllowSound { get; set; } = true;

    public bool AllowLiveControl { get; set; } = true;

    public byte? MaxIntensity { get; set; }

    public ushort? MaxDuration { get; set; }

    public DateTime CreatedAt { get; init; }

    // Navigations
    public Device Device { get; init; } = null!;
    public ICollection<UserShareInviteShocker> UserShareInviteShockerMappings { get; } = [];
    public ICollection<ShockerShareCode> ShockerShareCodes { get; } = [];
    public ICollection<UserShare> UserShares { get; } = [];
    public ICollection<PublicShareShocker> PublicShareMappings { get; } = [];
}
