using OpenShock.Common.OpenShockDb;
using OpenShock.LiveControlGateway.Controllers;
using OpenShock.Serialization.Gateway;
using OpenShock.Serialization.Types;
using ShockerModelType = OpenShock.Serialization.Types.ShockerModelType;

namespace OpenShock.LiveControlGateway.Mappers;

public static class FbsMapper
{
    public static ShockerModelType ToFbsModelType(Common.OpenShockDb.ShockerModelType type)
    {
        return type switch
        {
            Common.OpenShockDb.ShockerModelType.CaiXianlin => ShockerModelType.CaiXianlin,
            Common.OpenShockDb.ShockerModelType.PetTrainer => ShockerModelType.Petrainer,
            Common.OpenShockDb.ShockerModelType.Petrainer998DR => ShockerModelType.Petrainer998DR,
            Common.OpenShockDb.ShockerModelType.WellturnT330 => ShockerModelType.WellturnT330,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };
    }

    public static ShockerCommandType ToFbsCommandType(ControlType type)
    {
        return type switch
        {
            ControlType.Stop => ShockerCommandType.Stop,
            ControlType.Shock => ShockerCommandType.Shock,
            ControlType.Vibrate => ShockerCommandType.Vibrate,
            ControlType.Sound => ShockerCommandType.Sound,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };
    }

    public static ShockerCommand ToFbsShockerCommand(HubCommand control)
    {
        return new ShockerCommand
        {
            Model = ToFbsModelType(control.Model),
            Id = control.RfId,
            Type = ToFbsCommandType(control.Type),
            Intensity = control.Intensity,
            Duration = control.Duration
        };
    }

    public static Serialization.Deprecated.DoNotUse.V1.ShockerCommand ToLegacyCommand(HubCommand control) => new()
    {
        Model = ToFbsModelType(control.Model),
        // V1 firmware serialized Petrainer998DR RF IDs with an extra shift.
        Id = control.Model == Common.OpenShockDb.ShockerModelType.Petrainer998DR
            ? (ushort)(control.RfId >> 1) : control.RfId,
        Type = ToFbsCommandType(control.Type),
        Intensity = control.Intensity,
        Duration = control.Duration
    };
}
