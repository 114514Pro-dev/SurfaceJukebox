using LabApi.Features.Wrappers;
using UnityEngine;

namespace SurfaceJukebox.Tower;

internal static class WarheadMount
{
    // Door-local centre of the vestibule's left wall when facing the control-room sign.
    // The full-width panel fits between the entrance pilaster and the door return.
    private static readonly Vector3 PanelWallCentre = new(-2.104f, 1.468f, -2.834f);
    private const float LyricsHeight = 1.21f;

    public static bool TryLocate(out Vector3 panel, out Quaternion rotation, out Vector3 lyrics)
    {
        panel = lyrics = default;
        rotation = Quaternion.identity;
        var door = Door.Get("SURFACE_NUKE");
        if (door == null || door.IsDestroyed) return false;

        Quaternion doorRotation = door.Rotation;
        Vector3 centre = door.Position + doorRotation * PanelWallCentre;
        Vector3 normal = doorRotation * Vector3.right;
        Vector3 up = doorRotation * Vector3.up;
        int mask = LayerMask.GetMask("Default");
        if (!TryFace(centre, normal, mask, out var panelFace)
            || !TryFace(centre + up * LyricsHeight, normal, mask, out var lyricsFace)
            || panelFace.collider != lyricsFace.collider)
        {
            return false;
        }

        rotation = Quaternion.LookRotation(-panelFace.normal, up);
        panel = panelFace.point + panelFace.normal * 0.025f;
        lyrics = lyricsFace.point + lyricsFace.normal * 0.018f;
        return true;
    }

    private static bool TryFace(Vector3 centre, Vector3 normal, int mask, out RaycastHit hit)
        => Physics.Raycast(centre + normal * 0.3f, -normal, out hit, 0.4f, mask, QueryTriggerInteraction.Ignore)
            && hit.collider is MeshCollider
            && (hit.point - centre).sqrMagnitude < 0.0025f
            && Vector3.Dot(hit.normal, normal) > 0.99f;
}
