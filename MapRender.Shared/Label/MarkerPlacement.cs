using MapRender.Raster;

namespace MapRender.Label
{
    /// <summary>
    /// One sprite already painted along a line into a tile's bitmap (LineMarkerPlacer) -
    /// bike/hiking route shields, one-way arrows, flow-direction arrows - reported to the label
    /// pass so text can be kept from colliding with it.
    ///
    /// Real precedent: markers are genuine collision objects in the real renderer too. It
    /// instantiates the same line-following collision machinery for both, side by side -
    /// `CCollisionObjectOnLine::GetLineParts&lt;MapControl::DynamicMap::CMarkerOnLine&gt;`
    /// (func6144 in the .dcmp) sits directly alongside the `CTextOnLine` instantiation
    /// (func6217), so a marker and a label along the same road contend for space through one
    /// shared collision scene.
    ///
    /// The asymmetry to remember: unlike a label, a marker CANNOT be dropped when it loses -
    /// it is already rasterized into the tile bitmap by the time the label pass runs. It is
    /// therefore inserted into the collision index as an unconditional obstacle
    /// (CollisionIndex.AddObstacle), never via TryPlace, and text yields to it.
    /// </summary>
    public struct MarkerPlacement
    {
        /// <summary>Sprite centre in GLOBAL display-tile pixel space (displayX*OutputSize +
        /// local) - the same continuous, tile-independent convention
        /// LabelCandidate.Polyline uses, so the label pass can consume both the same way.</summary>
        public Vec2 Center;

        /// <summary>Half the sprite's drawn size (native size * the symbolizer's transform
        /// scale), i.e. its extent either side of Center before rotation.</summary>
        public float HalfWidth;
        public float HalfHeight;

        /// <summary>Rotation about Center, radians, clockwise in screen space - the same angle
        /// SpriteBlitter.Blit was given, so the collision box matches the pixels actually
        /// painted. 0 for a marker placed without direction-auto.</summary>
        public float AngleRadians;

        public MarkerPlacement(Vec2 center, float halfWidth, float halfHeight, float angleRadians)
        {
            Center = center;
            HalfWidth = halfWidth;
            HalfHeight = halfHeight;
            AngleRadians = angleRadians;
        }
    }
}
