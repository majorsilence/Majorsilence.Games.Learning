using Majorsilence.Games.Core.GameObjects;
using Majorsilence.Games.Core.Rendering;
using Majorsilence.Games.Core.Textures;

namespace Majorsilence.Games.Core.Tilemaps;

/// <summary>
/// Renders a grid of tile indices, addressed as tiles[row, col], as a flat
/// orthogonal (non-isometric) map - for side-scroller/platformer levels. Unlike
/// IsometricTilemap, tiles don't visually overlap so no per-tile depth-sort
/// against moving sprites is needed - the whole map draws as one ZIndex layer.
/// A tile index below zero is treated as empty and skipped.
/// </summary>
public class FlatTilemap : GameObject
{
    private readonly int[,] _tiles;
    private readonly SpriteSheet _tileset;
    private readonly int _tileWidth;
    private readonly int _tileHeight;
    private readonly int[,] _elevations;
    private readonly bool _raised;

    public FlatTilemap(int[,] tiles, SpriteSheet tileset, int tileWidth, int tileHeight, int[,]? elevations = null)
    {
        _tiles = tiles;
        _tileset = tileset;
        _tileWidth = tileWidth;
        _tileHeight = tileHeight;
        _elevations = elevations ?? new int[tiles.GetLength(0), tiles.GetLength(1)];
        _raised = elevations is not null;
    }

    /// <summary>World pixel size of the whole grid - handy for camera bounds clamping.</summary>
    public int PixelWidth => _tiles.GetLength(1) * _tileWidth;
    public int PixelHeight => _tiles.GetLength(0) * _tileHeight;

    public int Rows => _tiles.GetLength(0);
    public int Columns => _tiles.GetLength(1);

    /// <summary>Rewrites one tile's frame index (below zero = empty) - runtime map mutation, e.g. a TNT blast opening a wall.</summary>
    public void SetTile(int column, int row, int frameIndex)
    {
        if (row < 0 || row >= Rows || column < 0 || column >= Columns) return;
        _tiles[row, column] = frameIndex;
    }

    public override void Update(float deltaTime)
    {
        // Tile layout is static; nothing to update.
    }

    /// <summary>Elevation (world pixels) of the given tile, or 0 if out of range.</summary>
    public int GetElevationPixels(int column, int row)
    {
        var rows = _elevations.GetLength(0);
        var columns = rows == 0 ? 0 : _elevations.GetLength(1);
        if (row < 0 || row >= rows || column < 0 || column >= columns) return 0;
        return _elevations[row, column];
    }

    /// <summary>
    /// The first and last tile index along one axis that overlaps the screen,
    /// given where tile 0 lands on it. Last is below first when none do.
    /// </summary>
    public static (int First, int Last) VisibleRange(int origin, int viewport, int tileSize, int count)
    {
        if (viewport <= 0) return (0, count - 1);
        var first = Math.Max(0, (int)Math.Floor(-origin / (double)tileSize));
        var last = Math.Min(count - 1, (int)Math.Floor((viewport - 1 - origin) / (double)tileSize));
        return (first, last);
    }

    public override void Render(Camera camera)
    {
        var rows = _tiles.GetLength(0);
        var columns = _tiles.GetLength(1);

        // Draw only what the camera can see, so a large map costs no more per
        // frame than a small one. A camera with no viewport set draws it all.
        var (originX, originY) = camera.WorldToScreen(X, Y);
        var (firstColumn, lastColumn) = VisibleRange(originX, camera.ViewportWidth, _tileWidth, columns);
        var (firstRow, lastRow) = VisibleRange(originY, camera.ViewportHeight, _tileHeight, rows);
        // Raised tiles can hang into view from below, so elevated maps are not
        // culled vertically.
        if (_raised) (firstRow, lastRow) = (0, rows - 1);

        for (var row = firstRow; row <= lastRow; row++)
        {
            for (var column = firstColumn; column <= lastColumn; column++)
            {
                var tileIndex = _tiles[row, column];
                if (tileIndex < 0) continue;

                var worldX = X + column * _tileWidth;
                var worldY = Y + row * _tileHeight - _elevations[row, column];
                var (screenX, screenY) = camera.WorldToScreen(worldX, worldY);
                _tileset.Render(screenX, screenY, tileIndex);
            }
        }
    }
}
