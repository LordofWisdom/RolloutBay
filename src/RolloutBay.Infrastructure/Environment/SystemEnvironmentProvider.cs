using RolloutBay.Domain.Abstractions;

namespace RolloutBay.Infrastructure.Environment;

public sealed class SystemEnvironmentProvider : ISystemEnvironmentProvider
{
    public SystemEnvironmentSnapshot GetEnvironment()
    {
        var info = SystemEnvironmentDetector.Detect();
        return new SystemEnvironmentSnapshot(
            MachineName: info.MachineName,
            UserIdentity: info.UserIdentity,
            OsDescription: info.OsDescription,
            OsVersion: info.OsVersion,
            Architecture: info.Architecture,
            IsElevated: info.IsElevated,
            JoinType: info.JoinType);
    }
}
