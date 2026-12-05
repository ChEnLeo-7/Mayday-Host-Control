using System;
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
            if (IsLocalHostSteamId(steamId)) return Loc.T("You cannot eliminate the host");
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
            if (IsLocalHostSteamId(steamId)) return Loc.T("You cannot eliminate the host");
            var player = GetLivePlayer(steamId);
            if (player == null) return Loc.T("Player is no longer online");
            if (!player.IsDead) return Loc.T("Player is already alive");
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
