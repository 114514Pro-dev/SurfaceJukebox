using UnityEngine;
using Scp914Room = LabApi.Features.Wrappers.Scp914;

namespace SurfaceJukebox.Tower;

internal static class Scp914Mount
{
    // LCZ_914's intake-side wall is at local Z 7.378. The bay runs from the return wall
    // at X -2.61 to the booth at X 3.7, with the fixtures starting at Y 2.44.
    private static readonly Vector3 PanelWallCentre = new(-0.5f, 1.55f, 7.378f);
    private static readonly Vector3 LyricsWallCentre = new(1.6f, 1.55f, 7.378f);

    public static bool TryLocate(out Vector3 panel, out Quaternion rotation, out Vector3 lyrics)
    {
        panel = lyrics = default;
        rotation = Quaternion.identity;

        if (Scp914Room.Instance is not { } scp914) return false;

        Transform room = scp914.Transform;
        int mask = LayerMask.GetMask("Default");
        if (!TryFindWall(room, PanelWallCentre, mask, out var panelFace)
            || !TryFindWall(room, LyricsWallCentre, mask, out var lyricsFace)
            || panelFace.collider != lyricsFace.collider
            || Mathf.Abs(Vector3.Dot(lyricsFace.point - panelFace.point, panelFace.normal)) > 0.02f)
        {
            return false;
        }

        rotation = Quaternion.LookRotation(-panelFace.normal, room.up);
        panel = panelFace.point + panelFace.normal * 0.025f;
        lyrics = lyricsFace.point + lyricsFace.normal * 0.018f;
        return true;
    }

    private static bool TryFindWall(Transform room, Vector3 localCentre, int mask, out RaycastHit hit)
    {
        Vector3 centre = room.TransformPoint(localCentre);
        Vector3 forward = room.forward;
        return Physics.Raycast(centre - forward * 0.35f, forward, out hit, 0.5f, mask, QueryTriggerInteraction.Ignore)
            && hit.collider.transform.IsChildOf(room)
            && Vector3.Dot(hit.normal, -forward) > 0.99f;
    }
}
