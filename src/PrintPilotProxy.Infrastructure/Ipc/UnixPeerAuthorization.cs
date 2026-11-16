using System.Collections.Generic;
using System.Linq;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>Who is on the other end of a Unix domain socket, as the kernel reports it.</summary>
/// <param name="ProcessId">Peer process id, or 0 when the platform does not report it.</param>
/// <param name="UserId">Effective user id of the peer.</param>
/// <param name="GroupId">Effective (primary) group id of the peer.</param>
/// <param name="SupplementaryGroups">Further groups of the peer (may include the primary group).</param>
public sealed record UnixPeerCredentials(int ProcessId, int UserId, int GroupId, IReadOnlyList<int> SupplementaryGroups);

/// <summary>Which Unix accounts the service treats as privileged.</summary>
/// <param name="ServiceUserId">The service's own effective user id (the dedicated <c>printpilotproxy</c> user).</param>
/// <param name="ManagementGroupId">
/// The group that owns the management socket: the service's effective group (<c>printpilotproxy</c> under the shipped
/// systemd unit and launchd plist). Its members may manage the proxy.
/// </param>
public sealed record UnixManagementPolicy(int ServiceUserId, int ManagementGroupId);

/// <summary>
/// Maps Unix peer credentials onto <see cref="IpcClientIdentity"/>, so the platform-neutral
/// <see cref="IpcSecurityValidator"/> makes the decision on every platform:
/// <list type="bullet">
///   <item>root (uid 0) and the service account count as LocalSystem: always allowed.</item>
///   <item>
///     a member of the management group counts as the Windows "person at the console": allowed to change settings
///     unless <c>Ipc:RequireAdministrator</c> is true, in which case only root (sudo) and the service account may.
///   </item>
///   <item>anyone else: read-only commands only (the socket mode 0660 normally keeps them from connecting at all).</item>
/// </list>
/// </summary>
public static class UnixPeerAuthorization
{
    public static IpcClientIdentity CreateIdentity(UnixPeerCredentials? peer, UnixManagementPolicy policy)
    {
        if (peer is null)
        {
            return IpcClientIdentity.Unknown;
        }

        var isRoot = peer.UserId == 0;
        var isServiceAccount = peer.UserId == policy.ServiceUserId;
        var inManagementGroup = peer.GroupId == policy.ManagementGroupId
                                || peer.SupplementaryGroups.Contains(policy.ManagementGroupId);
        // Group 0 (root/wheel) on its own must not grant anything when the service itself runs with gid 0: then the
        // management group is gid 0 and only root, which is caught above, should pass.
        if (policy.ManagementGroupId == 0)
        {
            inManagementGroup = false;
        }

        var privileged = isRoot || isServiceAccount;
        return new IpcClientIdentity
        {
            UserSid = $"uid={peer.UserId}",
            Name = isRoot ? "root" : $"uid {peer.UserId}",
            SessionId = peer.ProcessId,
            UnixUserId = peer.UserId,
            IsLocalSystem = privileged,
            IsAdministrator = privileged,
            IsInteractiveUser = inManagementGroup,
            IsActiveConsoleUser = privileged || inManagementGroup
        };
    }
}
