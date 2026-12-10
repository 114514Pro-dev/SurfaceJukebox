using SurfaceJukebox.Config;
using UnityEngine;

namespace SurfaceJukebox.Tower;

internal sealed class TowerArea
{
    private readonly StationLayout _config;

    public TowerArea(StationLayout config) => _config = config;

    public bool Contains(Vector3 position) => Near(position, 0f);

    /// <summary>Inside the room, or within <paramref name="margin"/> metres of it.</summary>
    public bool Near(Vector3 position, float margin)
    {
        Vector3 min = Vector3.Min(_config.BoundsMin, _config.BoundsMax) - Vector3.one * margin;
        Vector3 max = Vector3.Max(_config.BoundsMin, _config.BoundsMax) + Vector3.one * margin;
        return position.x >= min.x && position.x <= max.x
            && position.y >= min.y && position.y <= max.y
            && position.z >= min.z && position.z <= max.z;
    }

}
