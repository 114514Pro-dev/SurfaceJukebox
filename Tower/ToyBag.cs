using System;
using System.Collections.Generic;
using LabApi.Features.Wrappers;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;
using PrimitiveFlags = AdminToys.PrimitiveFlags;

namespace SurfaceJukebox.Tower;

/// <summary>
/// Spawns static admin toys relative to one origin and destroys them together. Every toy is created with
/// <c>networkSpawn: false</c>, fully configured, then spawned, so the first replication carries its final state.
/// </summary>
internal sealed class ToyBag
{
    private readonly List<AdminToy> _toys = new();

    public Vector3 Origin { get; set; }

    public Quaternion Rotation { get; set; } = Quaternion.identity;

    public float Scale { get; set; } = 1f;

    /// <summary>When set, the bag's toys reach only this audience instead of every player.</summary>
    public TowerAudience? Audience { get; set; }

    public bool IsSpawned => _toys.Count > 0;

    /// <summary>A map reload destroys admin toys; the owner then rebuilds.</summary>
    public bool IsStale
    {
        get
        {
            foreach (AdminToy toy in _toys)
            {
                if (toy.IsDestroyed)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public int Count => _toys.Count;

    public Vector3 World(Vector3 local) => Origin + Rotation * (local * Scale);

    public PrimitiveObjectToy Box(Vector3 local, Vector3 size, Color color, bool collidable = false, PrimitiveType type = PrimitiveType.Cube, Quaternion? localRotation = null)
    {
        PrimitiveObjectToy toy = PrimitiveObjectToy.Create(World(local), Rotation * (localRotation ?? Quaternion.identity), size * Scale, networkSpawn: false);
        toy.Type = type;
        toy.Flags = collidable ? PrimitiveFlags.Visible | PrimitiveFlags.Collidable : PrimitiveFlags.Visible;
        toy.Color = color;
        toy.IsStatic = true;
        Spawn(toy);
        _toys.Add(toy);
        return toy;
    }

    /// <summary>
    /// World text, readable by a viewer looking along this bag's +Z. <paramref name="widthMeters"/> is the
    /// layout width; glyph height in metres is TMP size x scale x 0.05, with scale = width / (units x 0.05).
    /// </summary>
    public TextToy Text(Vector3 local, float widthMeters, float displayUnits, string format, Quaternion? localRotation = null, string? argument = null)
    {
        float scale = widthMeters * Scale / (displayUnits * 0.05f);
        TextToy toy = TextToy.Create(World(local), Rotation * (localRotation ?? Quaternion.identity), Vector3.one * scale, networkSpawn: false);
        toy.DisplaySize = new Vector2(displayUnits, 40f);
        toy.TextFormat = format;
        if (argument != null)
        {
            // The client shows the raw format while Arguments is empty, so the first value ships with the spawn.
            toy.Arguments.Add(argument);
        }

        toy.IsStatic = true;
        Spawn(toy);
        _toys.Add(toy);
        return toy;
    }

    public InteractableToy Button(Vector3 local, Vector3 size, float holdSeconds, Action<Player> onPressed)
    {
        InteractableToy toy = InteractableToy.Create(World(local), Rotation, size * Scale, networkSpawn: false);
        toy.Shape = AdminToys.InvisibleInteractableToy.ColliderShape.Box;
        toy.InteractionDuration = holdSeconds;
        toy.IsStatic = true;
        if (holdSeconds > 0f)
        {
            toy.OnSearched += onPressed;
        }
        else
        {
            toy.OnInteracted += onPressed;
        }

        Spawn(toy);
        _toys.Add(toy);
        return toy;
    }

    public LightSourceToy Light(Vector3 worldPosition, Color color, float intensity, float range)
    {
        LightSourceToy toy = LightSourceToy.Create(worldPosition, networkSpawn: false);
        toy.Color = color;
        toy.Intensity = intensity;
        toy.Range = range;
        toy.ShadowType = LightShadows.None;
        toy.IsStatic = true;
        Spawn(toy);
        _toys.Add(toy);
        return toy;
    }

    private void Spawn(AdminToy toy)
    {
        if (Audience != null)
        {
            Audience.Spawn(toy);
        }
        else
        {
            toy.Spawn();
        }
    }

    /// <summary>Takes ownership of a toy configured and spawned elsewhere, so it is cleared with the bag.</summary>
    public void Adopt(AdminToy toy) => _toys.Add(toy);

    public bool Owns(Collider collider)
    {
        foreach (AdminToy toy in _toys)
        {
            if (!toy.IsDestroyed && collider != null && collider.transform.IsChildOf(toy.GameObject.transform))
            {
                return true;
            }
        }

        return false;
    }

    public void Clear()
    {
        for (int i = _toys.Count - 1; i >= 0; i--)
        {
            try
            {
                if (!_toys[i].IsDestroyed)
                {
                    _toys[i].Destroy();
                }
            }
            catch (Exception ex) when (ex is NullReferenceException or MissingReferenceException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warn($"[SurfaceJukebox] Failed to destroy tower toy: {ex.GetBaseException().Message}");
            }
        }

        _toys.Clear();
    }
}
