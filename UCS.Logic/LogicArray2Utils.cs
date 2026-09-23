namespace UCS.Logic;

// C# port of libg.so 30.125 LogicArray2Utils::findClosestRect (@0x2fa5b8, .text vaddr).
// Used by the client's LogicLoadLayoutCommand::calculatePositions (0x2b2204) to auto-place
// objects that have no saved position in a base layout: it scans the whole occupancy grid
// row-major (y outer, x inner) and returns the top-left corner of the w*h rect whose cells
// all equal `value` (the caller passes -1 = "free"), minimizing the squared euclidean
// distance to `point`. Ties keep the first rect in scan order (the comparison is strict `<`).
// Returns false when nothing fits; `out` is only written on success.
//
// Matches the disassembly exactly, including the two quirks:
//   - the initial best is INT_MAX (mvn r2,#0x80000000 @0x2fa61c), the "not found" sentinel;
//   - a degenerate w <= 0 or h <= 0 is treated as always fitting (@0x2fa64e blt / @0x2fa65c blt),
//     so the rect at the closest position is returned without any cell check.
internal static class LogicArray2Utils
{
    internal static bool FindClosestRect(int w, int h, int value, LogicArray2 grid, LogicVector2 point, ref LogicVector2 out_)
    {
        // libg asserts grid/point/out pointers non-null (@0x2fa5cc..0x2fa5f8); LogicVector2 is a
        // value type in this port, so only the grid reference can be null here.
        if (grid == null)
            return false;

        if (grid.Height < h) // @0x2fa608
            return false;
        if (grid.Width < w) // @0x2fa62e
            return false;

        int best = int.MaxValue;
        int maxY = grid.Height + 1 - h; // @0x2fa614 — exclusive bound for the top-left y
        int maxX = grid.Width + 1 - w; // @0x2fa620 — exclusive bound for the top-left x

        for (int y = 0; y < maxY; y++) // @0x2fa62c..0x2fa6c8
        {
            for (int x = 0; x < maxX; x++) // @0x2fa636..0x2fa6bc
            {
                int dx = x - point.X; // @0x2fa63c
                int dy = y - point.Y; // @0x2fa640
                int dist = dx * dx + dy * dy; // @0x2fa644 muls/mla
                if (dist >= best) // @0x2fa648 — strict <, first (top-left-most) rect wins ties
                    continue;

                bool fits = true;
                for (int yy = 0; yy < h; yy++) // @0x2fa65a..0x2fa69c
                {
                    for (int xx = 1; xx <= w; xx++) // @0x2fa664..0x2fa68a (dx counts 1..w)
                    {
                        if (grid.Get(x + xx - 1, y + yy) != value) // @0x2fa672 getEii, cmp @0x2fa676
                        {
                            fits = false;
                            break;
                        }
                    }
                    if (!fits)
                        break;
                }

                if (fits) // @0x2fa6a0 beq
                {
                    out_.X = x; // @0x2fa6ae
                    out_.Y = y; // @0x2fa6b4
                    best = dist; // @0x2fa6ac mov r2, r3
                }
            }
        }

        return best != int.MaxValue; // @0x2fa6cc..0x2fa6d4
    }
}

// int grid, mirrors libg LogicArray2: dims at +0x10 (width) / +0x14 (height),
// cells via getEii/setEiii. calculatePositions builds it with 0 = blocked terrain
// and -1 = free, then paints object ids over their footprints (fillRect).
internal class LogicArray2
{
    internal readonly int[] Cells;

    internal LogicArray2(int width, int height, int initialValue)
    {
        Width = width;
        Height = height;
        Cells = new int[width * height];
        for (int i = 0; i < Cells.Length; i++)
            Cells[i] = initialValue;
    }

    internal int Width { get; }
    internal int Height { get; }

    internal int Get(int x, int y) => Cells[y * Width + x];

    internal void Set(int x, int y, int value) => Cells[y * Width + x] = value;
}

internal struct LogicVector2
{
    internal int X;
    internal int Y;

    internal LogicVector2(int x, int y)
    {
        X = x;
        Y = y;
    }
}
