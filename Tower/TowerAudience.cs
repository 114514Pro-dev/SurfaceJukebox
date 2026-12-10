using System;
using System.Collections.Generic;
using System.Reflection;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles;
using UnityEngine;

namespace SurfaceJukebox.Tower;

/// <summary>
/// Interest management for the tower's toys. The game's <c>CustomInterestManagement</c> sends every networked
/// object, and every change to it, to every player, so a light show nobody outside can see would still cost each
/// player on the server bandwidth. Toys spawned through an audience are <see cref="Visibility.ForceHidden"/>
/// (native spawning, late joins and rebuilds then leave them out) and shown only to players near the tower and
/// the spectators watching them. A player who walks in gets the toys as they are now; one who leaves has them
/// removed. <see cref="Refresh"/> keeps the set current; call it a few times a second.
/// </summary>
internal sealed class TowerAudience
{
    private static readonly MethodInfo AddObserver =
        typeof(NetworkIdentity).GetMethod("AddObserver", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException("Mirror.NetworkIdentity.AddObserver");

    private static readonly MethodInfo RemoveFromObserving =
        typeof(NetworkConnectionToClient).GetMethod("RemoveFromObserving", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException("Mirror.NetworkConnectionToClient.RemoveFromObserving");

    private readonly TowerArea _area;
    private readonly float _showMargin;
    private readonly float _hideMargin;

    // In spawn order, so a parent always comes before its children: shown in this order, hidden in reverse.
    private readonly List<AdminToy> _toys = new();
    private readonly HashSet<NetworkConnectionToClient> _viewers = new();
    private readonly HashSet<NetworkConnectionToClient> _next = new();

    /// <param name="showMargin">How far outside the room a player starts receiving the toys.</param>
    /// <param name="hideMargin">How far out they keep them, so walking along the edge does not respawn them.</param>
    public TowerAudience(TowerArea area, float showMargin, float hideMargin)
    {
        _area = area;
        _showMargin = showMargin;
        _hideMargin = Mathf.Max(showMargin, hideMargin);
    }

    /// <summary>Players the toys are sent to now.</summary>
    public int ViewerCount => _viewers.Count;

    /// <summary>Spawns a configured toy hidden from everyone but the current audience. Spawn parents before children.</summary>
    public void Spawn(AdminToy toy)
    {
        toy.Base.netIdentity.visible = Visibility.ForceHidden;
        toy.Spawn();
        _toys.Add(toy);
        foreach (NetworkConnectionToClient viewer in _viewers)
        {
            Show(toy, viewer);
        }
    }

    public void Refresh()
    {
        _toys.RemoveAll(t => t.IsDestroyed);

        // A connection that dropped or went unready (round restart) has already lost its observers in Mirror.
        _viewers.RemoveWhere(c => !IsLive(c));

        _next.Clear();
        foreach (Player player in Player.ReadyList)
        {
            if (!player.IsHost && !player.IsDummy && player.Connection is NetworkConnectionToClient connection && IsLive(connection)
                && Wants(player, _viewers.Contains(connection) ? _hideMargin : _showMargin))
            {
                _next.Add(connection);
            }
        }

        foreach (NetworkConnectionToClient viewer in _viewers)
        {
            if (!_next.Contains(viewer))
            {
                for (int i = _toys.Count - 1; i >= 0; i--)
                {
                    Hide(_toys[i], viewer);
                }
            }
        }

        foreach (NetworkConnectionToClient viewer in _next)
        {
            if (!_viewers.Contains(viewer))
            {
                foreach (AdminToy toy in _toys)
                {
                    Show(toy, viewer);
                }
            }
        }

        _viewers.Clear();
        _viewers.UnionWith(_next);
    }

    /// <summary>After a map reload: the old toys and observers are gone.</summary>
    public void Reset()
    {
        _toys.Clear();
        _viewers.Clear();
    }

    private bool Wants(Player player, float margin)
    {
        try
        {
            if (player.Role is RoleTypeId.Spectator or RoleTypeId.Overwatch)
            {
                Player? target = player.CurrentlySpectating;
                return target != null && target.IsAlive && _area.Near(target.Position, margin);
            }

            return player.IsAlive && _area.Near(player.Position, margin);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLive(NetworkConnectionToClient connection)
        => connection.isReady
            && NetworkServer.connections.TryGetValue(connection.connectionId, out NetworkConnectionToClient? live)
            && live == connection;

    private static void Show(AdminToy toy, NetworkConnectionToClient viewer)
    {
        if (!toy.IsDestroyed)
        {
            AddObserver.Invoke(toy.Base.netIdentity, [viewer]);
        }
    }

    private static void Hide(AdminToy toy, NetworkConnectionToClient viewer)
    {
        if (toy.IsDestroyed)
        {
            return;
        }

        NetworkIdentity identity = toy.Base.netIdentity;
        if (identity.observers.Remove(viewer.connectionId))
        {
            RemoveFromObserving.Invoke(viewer, [identity, false]);
        }
    }
}
