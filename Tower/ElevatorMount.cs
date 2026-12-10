using System.Linq;
using LabApi.Features.Wrappers;
using MapGeneration;
using UnityEngine;

namespace SurfaceJukebox.Tower;

internal static class ElevatorMount
{
    // Surveyed against the static mesh in each Entrance Zone gate prefab. Gate A uses
    // the lower landing's diagonal wall. Gate B faces the cargo lift across its landing.
    private static readonly Vector3 GateAPanel = new(5.234f, 1.55f, -5.972f);
    private static readonly Vector3 GateALyrics = new(4.309f, 1.55f, -7.823f);
    private static readonly Vector3 GateAIntoWall = new Vector3(2f, 0f, -1f).normalized;
    private static readonly Vector3 GateBPanel = new(-0.602f, 4.439f, -6.81f);
    private static readonly Vector3 GateBLyrics = new(-0.602f, 4.439f, -4.96f);

    public static bool TryLocate(bool gateA, out Vector3 panel, out Quaternion rotation, out Vector3 lyrics)
    {
        panel = lyrics = default;
        rotation = Quaternion.identity;

        RoomName roomName = gateA ? RoomName.EzGateA : RoomName.EzGateB;
        var room = Room.List.FirstOrDefault(candidate => candidate.Name == roomName && !candidate.IsDestroyed);
        if (room == null) return false;

        Transform root = room.Transform;
        Vector3 intoWall = root.TransformDirection(gateA ? GateAIntoWall : Vector3.left);
        int mask = LayerMask.GetMask("Default");
        if (!TryFindFace(root, gateA ? GateAPanel : GateBPanel, intoWall, mask, out var panelFace)
            || !TryFindFace(root, gateA ? GateALyrics : GateBLyrics, intoWall, mask, out var lyricsFace)
            || panelFace.collider != lyricsFace.collider)
        {
            return false;
        }

        rotation = Quaternion.LookRotation(-panelFace.normal, root.up);
        // The Gate B wall's trim projects 2.2 cm at the outer edges.
        panel = panelFace.point + panelFace.normal * (gateA ? 0.025f : 0.035f);
        lyrics = lyricsFace.point + lyricsFace.normal * (gateA ? 0.018f : 0.035f);
        return true;
    }

    private static bool TryFindFace(Transform root, Vector3 roomPoint, Vector3 intoWall, int mask, out RaycastHit hit)
    {
        Vector3 centre = root.TransformPoint(roomPoint);
        return Physics.Raycast(centre - intoWall * 0.35f, intoWall, out hit, 0.45f, mask, QueryTriggerInteraction.Ignore)
            && hit.collider is MeshCollider
            && hit.collider.transform.IsChildOf(root)
            && (hit.point - centre).sqrMagnitude < 0.0025f
            && Vector3.Dot(hit.normal, -intoWall) > 0.99f;
    }
}
