using System;
using System.Collections.Generic;
using System.Linq;
using Mayday;
using Mirror;
using UnityEngine;

namespace MaydayHostControl
{
    public sealed partial class Plugin
    {
        private static PlayerNet GetLivePlayer(ulong steamId)
        {
            if (!NetworkServer.activeHost || steamId == 0) return null;
            foreach (var pair in Online.ToArray())
            {
                if (pair.Value == null || pair.Value.Pending || pair.Value.SteamId != steamId || pair.Key == null || pair.Key.identity == null) continue;
                var player = pair.Key.identity.GetComponent<PlayerNet>();
                if (player != null && player.NetworkSteamId == steamId) return player;
            }
            var local = NetworkServer.localConnection;
            var host = local != null && local.identity != null ? local.identity.GetComponent<PlayerNet>() : null;
            return host != null && host.SteamId == steamId ? host : null;
        }

        // ── 踢出 + 5 分钟临时拒连 ───────────────────────────────────────────────────
        // 被踢玩家的 SteamId → 解禁时刻（Time.unscaledTime 基准）。会话级、不落盘：
        // 过期后 IsTempKickBlocked 返回 false 并顺手清理，自动放行。按 SteamId 而不是 netId ——
        // 连接鉴权时（MaydayAuthenticator.OnAuthRequest）手上只有 SteamId，与原生 IsBanned 同一把钥匙。
        private static readonly Dictionary<ulong, float> TempKickUntil = new Dictionary<ulong, float>();
        // 5 分钟：TempKickSeconds 以秒计，配合 unscaledTime 使用。
        private const float TempKickSeconds = 300f;

        // 5 分钟临时拒连判定（挂在原生 IsBanned 的鉴权补丁上，与本地/在线黑名单同一处）。
        // 判定过程中顺带清理过期项：过期即放行，不落盘、不残留。
        internal static bool IsTempKickBlocked(ulong steamId)
        {
            if (steamId == 0 || TempKickUntil.Count == 0) return false;
            var now = Time.unscaledTime;
            List<ulong> expired = null;
            foreach (var pair in TempKickUntil)
            {
                if (now < pair.Value) continue;
                if (expired == null) expired = new List<ulong>();
                expired.Add(pair.Key);
            }
            if (expired != null)
                for (var i = 0; i < expired.Count; i++) TempKickUntil.Remove(expired[i]);
            return TempKickUntil.TryGetValue(steamId, out var until) && now < until;
        }

        // 卡片「踢出」：强制断开该玩家，并把他放进 5 分钟临时拒连名单（IsBanned 鉴权补丁据此拒绝重连）。
        private static string KickManagedPlayer(ulong steamId)
        {
            if (!NetworkServer.activeHost) return Loc.T("Only available when hosting a room");
            var player = GetLivePlayer(steamId);
            if (player == null) return Loc.T("Player is no longer online");
            var name = player.DisplayName;
            var conn = player.connectionToClient;
            var connId = conn != null ? conn.connectionId : -1;
            var disconnected = false;
            try
            {
                // 先登记再断开：原生 Kick 只是排期，0.3 秒后才真正 Disconnect，
                // 这段空档里的重连必须已经落在拒连名单上，否则会钻空子。
                TempKickUntil[steamId] = Time.unscaledTime + TempKickSeconds;
                if (Mayday.CrewModeration.Kick(player)) disconnected = true;
                // 已在原生踢出/封禁队列里：等它断开即可，不再重复操作。
                else if (Mayday.CrewModeration.IsLeaving(player)) disconnected = true;
                // 与批量踢出同一条通道：直接断底层连接（立即生效，无 0.3 秒延迟）。
                else if (conn != null) { conn.Disconnect(); disconnected = true; }
            }
            catch (Exception e)
            {
                LogEvent("kick-error", "steam=" + steamId + " error=" + e.Message);
            }
            if (!disconnected)
            {
                // 没断成就不该把人关在门外：撤销临时拒连，避免只封不踢。
                TempKickUntil.Remove(steamId);
                LogEvent("kick-fail", "steam=" + steamId + " name=" + name);
                return Loc.T("Failed to kick {0}", name);
            }
            LogEvent("kick", "steam=" + steamId + " name=" + name + " conn=" + connId + " blockedSeconds=300");
            return Loc.T("Kicked {0}; cannot rejoin for 5 minutes", name);
        }

        // ── 拉黑即断开 ─────────────────────────────────────────────────────────────
        // OpenBlockedReportWindow 记下的断开结果，提交举报时据此向房主确认「已断开 / 本就离线」。
        internal const int DisconnectPending = 0;   // 还没处理
        internal const int DisconnectDone = 1;      // 本模组已强制断开
        internal const int DisconnectOffline = 2;   // 拉黑时该玩家已经离线/已断开
        internal const int DisconnectFailed = 3;    // 断开失败

        // 强制断开一个玩家的连接（不写黑名单、不进 5 分钟名单）。
        // 拉黑入口与举报提交共用；返回 DisconnectOffline 表示「本来就已经断了」。
        internal static int DisconnectManagedPlayer(ulong steamId)
        {
            if (!NetworkServer.activeHost || steamId == 0) return DisconnectFailed;
            var player = GetLivePlayer(steamId);
            if (player == null) return DisconnectOffline;
            try
            {
                // 优先走原生 Kick：会先给对方「你已被踢出」的提示，0.3 秒后断开。
                if (Mayday.CrewModeration.Kick(player))
                {
                    LogEvent("ban-disconnect", "steam=" + steamId + " name=" + player.DisplayName + " via=native-kick");
                    return DisconnectDone;
                }
                // 原生排期失败（连接已关/已在队列）→ 直接断底层连接兜底。
                if (player.connectionToClient != null)
                {
                    player.connectionToClient.Disconnect();
                    LogEvent("ban-disconnect", "steam=" + steamId + " name=" + player.DisplayName + " via=disconnect");
                    return DisconnectDone;
                }
            }
            catch (Exception e)
            {
                LogEvent("ban-disconnect-error", "steam=" + steamId + " error=" + e.Message);
            }
            return DisconnectFailed;
        }

        private static bool IsPlayerEliminated(PlayerNet player) => player != null && player.IsDead;
        private static bool HostImmediateRevivePending;
        private static bool HostImmediateReviveBusy;

        internal static bool HostImmediateReviveAvailable
        {
            get
            {
                try
                {
                    var gs = Mayday.GameState.Instance;
                    var phase = gs != null ? gs.Phase : Mayday.GamePhase.GameOver;
                    return NetworkServer.activeHost && HostImmediateRevivePending && !HostImmediateReviveBusy &&
                        (phase == Mayday.GamePhase.PreShift || phase == Mayday.GamePhase.Ground || phase == Mayday.GamePhase.Flight);
                }
                catch { return false; }
            }
        }

        internal static void TickHostImmediateReviveState()
        {
            try
            {
                if (!NetworkServer.activeHost)
                {
                    HostImmediateRevivePending = false;
                    HostImmediateReviveBusy = false;
                    return;
                }
                var local = NetworkServer.localConnection;
                var host = local != null && local.identity != null ? local.identity.GetComponent<PlayerNet>() : null;
                var gs = Mayday.GameState.Instance;
                var phase = gs != null ? gs.Phase : Mayday.GamePhase.GameOver;
                if (host != null && host.IsDead && (phase == Mayday.GamePhase.PreShift || phase == Mayday.GamePhase.Ground || phase == Mayday.GamePhase.Flight))
                    HostImmediateRevivePending = true;
                if (phase == Mayday.GamePhase.GameOver)
                {
                    HostImmediateRevivePending = false;
                    HostImmediateReviveBusy = false;
                }
                if (HostImmediateReviveBusy && host != null && !host.IsDead && !host.IsSpectator)
                {
                    HostImmediateReviveBusy = false;
                    HostImmediateRevivePending = false;
                }
            }
            catch { }
        }

        internal static string ReviveHostImmediately()
        {
            if (!NetworkServer.activeHost) return Loc.T("Only available when hosting a room");
            if (!HostImmediateRevivePending) return Loc.T("No pending host revival");
            if (HostImmediateReviveBusy) return Loc.T("Revival already in progress");
            var local = NetworkServer.localConnection;
            var host = local != null && local.identity != null ? local.identity.GetComponent<PlayerNet>() : null;
            var gs = Mayday.GameState.Instance;
            if (host == null || gs == null) return Loc.T("Player is not initialized");
            if (!host.IsDead && !host.IsSpectator) return Loc.T("Host is already alive");
            var phase = gs.Phase;
            if (phase == Mayday.GamePhase.GameOver) return Loc.T("Host revival is no longer available");

            try
            {
                HostImmediateReviveBusy = true;
                host.ServerReleaseSeat();
                Vector3 scenePosition;
                float yaw;
                if (phase == Mayday.GamePhase.Flight)
                {
                    var plane = Mayday.Flight.PlaneFlight.Instance;
                    if (plane == null) throw new InvalidOperationException("flight is not initialized");
                    // CabinSpawn already returns a scene-space position, matching the native revive path.
                    scenePosition = Mayday.PlaneLayout.CabinSpawn(0);
                    yaw = plane.transform.eulerAngles.y;
                }
                else
                {
                    var site = Mayday.Airport.AirportSites.Find(gs.CurrentAirport);
                    if (site == null || site.spawnPoint == null) throw new InvalidOperationException("airport spawn point is unavailable");
                    scenePosition = Mayday.Airport.AirportSites.WorldToScene(site.spawnPoint.position);
                    yaw = site.spawnPoint.eulerAngles.y;
                }
                host.ServerRevive(scenePosition, yaw, host);
                LogEvent("host-immediate-revive", "phase=" + phase + " dead=" + host.IsDead + " spectator=" + host.IsSpectator);
                if (!host.IsDead && !host.IsSpectator)
                {
                    HostImmediateRevivePending = false;
                    HostImmediateReviveBusy = false;
                    return Loc.T("Host revived");
                }
                HostImmediateReviveBusy = false;
                return Loc.T("Host revival is pending");
            }
            catch (Exception e)
            {
                HostImmediateReviveBusy = false;
                LogEvent("host-immediate-revive-error", "error=" + e.Message);
                return Loc.T("Host revival failed");
            }
        }

        private static string EliminateManagedPlayer(ulong steamId)
        {
            if (!NetworkServer.activeHost) return Loc.T("Only available when hosting a room");
            // 用户明确要求房主可以淘汰自己：去掉原来的 IsLocalHostSteamId 拦截。
            // 房主死后由房主卡的 Respawn 按钮 / 面板的复活按钮（HostImmediateRevive）回来。
            var player = GetLivePlayer(steamId);
            if (player == null) return Loc.T("Player is no longer online");
            if (player.IsDead) return Loc.T("Player is already eliminated");
            player.ServerKill("Host control");
            LogEvent("player-eliminate", "steam=" + steamId + " dead=" + player.IsDead);
            return Loc.T("Eliminated {0}", player.DisplayName);
        }

        private static string EliminateAllRemotePlayers()
        {
            if (!NetworkServer.activeHost) return Loc.T("Only available when hosting a room");
            if (NetworkServer.localConnection == null) return Loc.T("Player is not initialized");
            var targets = Online.Where(x => x.Key != null && !IsLocalHostConnection(x.Key) && x.Value != null && !x.Value.Pending)
                .Select(x => x.Value.SteamId).Where(id => id != 0).Distinct().ToArray();
            var succeeded = 0;
            var failed = 0;
            foreach (var id in targets)
            {
                try
                {
                    var player = GetLivePlayer(id);
                    if (player == null) { failed++; continue; }
                    if (player.IsDead) continue;
                    EliminateManagedPlayer(id);
                    if (player.IsDead) succeeded++;
                    else failed++;
                }
                catch (System.Exception e)
                {
                    failed++;
                    LogEvent("eliminate-all-player-error", "steam=" + id + " error=" + e.Message);
                }
            }
            LogEvent("eliminate-all", "succeeded=" + succeeded + " failed=" + failed + " hostExcluded=true");
            return Loc.T("Bulk action completed: {0} succeeded, {1} failed", succeeded, failed);
        }

        private static string RespawnAllPlayers()
        {
            if (!NetworkServer.activeHost) return Loc.T("Only available when hosting a room");
            var local = NetworkServer.localConnection;
            var host = local != null && local.identity != null ? local.identity.GetComponent<PlayerNet>() : null;
            if (host == null) return Loc.T("Player is not initialized");
            if (host.IsDead) return Loc.T("Host must be alive to revive players");
            var targets = Online.Where(x => x.Key != null && !IsLocalHostConnection(x.Key) && x.Value != null && !x.Value.Pending)
                .Select(x => x.Value.SteamId).Where(id => id != 0).Distinct().ToArray();
            var succeeded = 0;
            var failed = 0;
            foreach (var id in targets)
            {
                try
                {
                    var player = GetLivePlayer(id);
                    if (player == null) { failed++; continue; }
                    if (!player.IsDead) continue;
                    // Match the per-player revive policy: native server revival at the host's current position.
                    player.ServerRevive(host.transform.position, host.transform.eulerAngles.y, host);
                    if (player.IsDead) failed++;
                    else succeeded++;
                }
                catch (System.Exception e)
                {
                    failed++;
                    LogEvent("respawn-all-player-error", "steam=" + id + " error=" + e.Message);
                }
            }
            LogEvent("respawn-all", "succeeded=" + succeeded + " failed=" + failed + " hostExcluded=true");
            return Loc.T("Bulk action completed: {0} succeeded, {1} failed", succeeded, failed);
        }

        private static string RespawnManagedPlayer(ulong steamId)
        {
            if (!NetworkServer.activeHost) return Loc.T("Only available when hosting a room");
            var player = GetLivePlayer(steamId);
            if (player == null) return Loc.T("Player is no longer online");
            if (!player.IsDead) return Loc.T("Player is already alive");
            if (IsLocalHostSteamId(steamId))
            {
                // 房主自我重生：下面的通用路径要拿「活着的房主」当复活锚点（host.IsDead 时锚不了），
                // 所以房主走专用复活——释放座位 + 按阶段取出生点（ReviveHostImmediately）。
                // Pending 正常由 InGameGui 每帧的 Tick 置位，这里直接置位再调，不依赖 GUI 是否在跑。
                HostImmediateRevivePending = true;
                return ReviveHostImmediately();
            }
            var local = NetworkServer.localConnection;
            var host = local != null && local.identity != null ? local.identity.GetComponent<PlayerNet>() : null;
            if (host == null) return Loc.T("Player is not initialized");
            if (host.IsDead) return Loc.T("Host must be alive to revive players");
            // User-selected policy: use the native server revival API at the host's location.
            // Keep the position in native scene coordinates, not ViewTransform/world-origin offsets.
            player.ServerRevive(host.transform.position, host.transform.eulerAngles.y, host);
            LogEvent("player-respawn", "steam=" + steamId + " nearHost=true dead=" + player.IsDead);
            return Loc.T("Respawned {0}", player.DisplayName);
        }
    }
}
