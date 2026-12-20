// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/QrCodeGenerator.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-dependency QR code encoder for quick mobile pairing with the Web HUD.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Text;

namespace HUDnopy.Services;

/// <summary>
/// Zero-dependency QR code encoder for quick mobile pairing with the Web HUD.
/// </summary>
internal static class QrCodeGenerator
{
    private readonly record struct VersionSpec(int Version, int Size, int DataCodewords, int Blocks, int EcPerBlock, int[] Alignments);

    // ISO/IEC 18004 EC Level L format strings (pre-encoded BCH(15,5) + mask 0x5412) for masks 0..7
    internal static readonly int[] EcLFormatWords =
    [
        0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976
    ];

    private static readonly VersionSpec[] Specs =
    {
        new(1, 21, 19, 1, 7, Array.Empty<int>()),
        new(2, 25, 34, 1, 10, new[] { 6, 18 }),
        new(3, 29, 55, 1, 15, new[] { 6, 22 }),
        new(4, 33, 80, 1, 20, new[] { 6, 26 }),
        new(5, 37, 108, 1, 26, new[] { 6, 30 }),
        new(6, 41, 136, 2, 18, new[] { 6, 34 }),
        new(7, 45, 156, 2, 20, new[] { 6, 22, 38 })
    };

    internal static bool[,]? BuildMatrix(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        byte[] payload = Encoding.UTF8.GetBytes(text);
        VersionSpec? chosen = null;
        foreach (var spec in Specs)
        {
            if (payload.Length + 2 <= spec.DataCodewords)
            {
                chosen = spec;
                break;
            }
        }
        if (chosen is null)
            return null;

        return EncodeMatrix(payload, chosen.Value);
    }

    private static bool[,] EncodeMatrix(byte[] payload, VersionSpec spec)
    {
        var bits = new List<bool>(spec.DataCodewords * 8);
        AppendBits(bits, 0b0100, 4); // Byte mode
        AppendBits(bits, payload.Length, 8);
        foreach (byte b in payload)
            AppendBits(bits, b, 8);

        int maxBits = spec.DataCodewords * 8;
        int terminator = Math.Min(4, maxBits - bits.Count);
        AppendBits(bits, 0, terminator);
        while (bits.Count % 8 != 0)
            bits.Add(false);

        byte[] data = new byte[spec.DataCodewords];
        for (int i = 0; i < bits.Count / 8; i++)
        {
            byte v = 0;
            for (int b = 0; b < 8; b++)
                v = (byte)((v << 1) | (bits[i * 8 + b] ? 1 : 0));
            data[i] = v;
        }
        int padIdx = bits.Count / 8;
        bool alt = false;
        while (padIdx < data.Length)
        {
            data[padIdx++] = alt ? (byte)0x11 : (byte)0xEC;
            alt = !alt;
        }

        int blockDataLen = spec.DataCodewords / spec.Blocks;
        var dataBlocks = new byte[spec.Blocks][];
        var ecBlocks = new byte[spec.Blocks][];
        for (int blk = 0; blk < spec.Blocks; blk++)
        {
            dataBlocks[blk] = new byte[blockDataLen];
            Array.Copy(data, blk * blockDataLen, dataBlocks[blk], 0, blockDataLen);
            ecBlocks[blk] = ComputeReedSolomon(dataBlocks[blk], spec.EcPerBlock);
        }

        var allBits = new List<bool>((spec.DataCodewords + spec.Blocks * spec.EcPerBlock) * 8);
        for (int i = 0; i < blockDataLen; i++)
        {
            for (int blk = 0; blk < spec.Blocks; blk++)
                AppendBits(allBits, dataBlocks[blk][i], 8);
        }
        for (int i = 0; i < spec.EcPerBlock; i++)
        {
            for (int blk = 0; blk < spec.Blocks; blk++)
                AppendBits(allBits, ecBlocks[blk][i], 8);
        }

        int n = spec.Size;
        var baseModules = new bool[n, n];
        var isFunction = new bool[n, n];

        PlaceFinder(baseModules, isFunction, 0, 0);
        PlaceFinder(baseModules, isFunction, n - 7, 0);
        PlaceFinder(baseModules, isFunction, 0, n - 7);

        for (int i = 8; i < n - 8; i++)
        {
            SetFunction(baseModules, isFunction, i, 6, i % 2 == 0);
            SetFunction(baseModules, isFunction, 6, i, i % 2 == 0);
        }

        if (spec.Alignments.Length > 0)
        {
            foreach (int cy in spec.Alignments)
            {
                foreach (int cx in spec.Alignments)
                {
                    if ((cx <= 8 && cy <= 8) || (cx >= n - 9 && cy <= 8) || (cx <= 8 && cy >= n - 9))
                        continue;
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                            SetFunction(baseModules, isFunction, cx + dx, cy + dy, dist != 1);
                        }
                    }
                }
            }
        }

        // Reserve format info areas + dark module
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                isFunction[8, i] = true;
                isFunction[i, 8] = true;
            }
        }
        for (int i = n - 8; i < n; i++)
        {
            isFunction[8, i] = true;
            isFunction[i, 8] = true;
        }
        SetFunction(baseModules, isFunction, 8, n - 8, true);

        // Version information blocks required for Version >= 7
        if (spec.Version >= 7)
        {
            int rem = spec.Version;
            for (int i = 0; i < 12; i++)
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int verBits = (spec.Version << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((verBits >> i) & 1) != 0;
                int a = n - 11 + (i % 3);
                int b = i / 3;
                SetFunction(baseModules, isFunction, a, b, bit);
                SetFunction(baseModules, isFunction, b, a, bit);
            }
        }

        // Evaluate all 8 ISO/IEC 18004 mask patterns and pick the lowest-penalty matrix
        bool[,]? bestModules = null;
        int bestPenalty = int.MaxValue;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseModules.Clone();
            int bitPos = 0;
            for (int right = n - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                bool upward = ((right + 1) & 2) == 0;
                for (int vert = 0; vert < n; vert++)
                {
                    int y = upward ? n - 1 - vert : vert;
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        if (isFunction[y, x]) continue;
                        bool dark = bitPos < allBits.Count && allBits[bitPos++];
                        if (IsMasked(mask, x, y)) dark = !dark;
                        candidate[y, x] = dark;
                    }
                }
            }

            WriteFormatBits(candidate, n, EcLFormatWords[mask]);
            int penalty = ComputeMaskPenalty(candidate, n);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestModules = candidate;
            }
        }

        return bestModules!;
    }

    private static bool IsMasked(int mask, int x, int y) => mask switch
    {
        0 => (x + y) % 2 == 0,
        1 => y % 2 == 0,
        2 => x % 3 == 0,
        3 => (x + y) % 3 == 0,
        4 => ((y / 2) + (x / 3)) % 2 == 0,
        5 => (x * y) % 2 + (x * y) % 3 == 0,
        6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
        7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
        _ => false
    };

    private static void WriteFormatBits(bool[,] modules, int n, int formatBits)
    {
        for (int i = 0; i <= 5; i++) modules[i, 8] = ((formatBits >> i) & 1) != 0;
        modules[7, 8] = ((formatBits >> 6) & 1) != 0;
        modules[8, 8] = ((formatBits >> 7) & 1) != 0;
        modules[8, 7] = ((formatBits >> 8) & 1) != 0;
        for (int i = 9; i < 15; i++) modules[8, 14 - i] = ((formatBits >> i) & 1) != 0;
        for (int i = 0; i < 8; i++) modules[8, n - 1 - i] = ((formatBits >> i) & 1) != 0;
        for (int i = 8; i < 15; i++) modules[n - 15 + i, 8] = ((formatBits >> i) & 1) != 0;
    }

    private static int ComputeMaskPenalty(bool[,] m, int n)
    {
        int penalty = 0;
        int darkCount = 0;

        // N1: 5+ consecutive same-color modules in rows/columns
        for (int y = 0; y < n; y++)
        {
            bool runColor = false;
            int runLen = 0;
            for (int x = 0; x < n; x++)
            {
                bool c = m[y, x];
                if (c) darkCount++;
                if (x == 0 || c != runColor)
                {
                    if (runLen >= 5) penalty += 3 + (runLen - 5);
                    runColor = c;
                    runLen = 1;
                }
                else
                {
                    runLen++;
                }
            }
            if (runLen >= 5) penalty += 3 + (runLen - 5);
        }

        for (int x = 0; x < n; x++)
        {
            bool runColor = false;
            int runLen = 0;
            for (int y = 0; y < n; y++)
            {
                bool c = m[y, x];
                if (y == 0 || c != runColor)
                {
                    if (runLen >= 5) penalty += 3 + (runLen - 5);
                    runColor = c;
                    runLen = 1;
                }
                else
                {
                    runLen++;
                }
            }
            if (runLen >= 5) penalty += 3 + (runLen - 5);
        }

        // N2: 2x2 same-color blocks
        for (int y = 0; y < n - 1; y++)
        {
            for (int x = 0; x < n - 1; x++)
            {
                bool c = m[y, x];
                if (m[y, x + 1] == c && m[y + 1, x] == c && m[y + 1, x + 1] == c)
                    penalty += 3;
            }
        }

        // N3: finder-like 1:1:3:1:1 patterns with 4 light modules on either side
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x <= n - 11; x++)
            {
                if (IsFinderLikeRow(m, x, y))
                    penalty += 40;
                if (IsFinderLikeCol(m, y, x))
                    penalty += 40;
            }
        }

        // N4: dark module balance deviation from 50%
        int total = n * n;
        int pctDiff = Math.Abs(darkCount * 200 - total * 100) / total;
        penalty += (pctDiff / 5) * 10;
        return penalty;

        static bool IsFinderLikeRow(bool[,] grid, int x, int y) =>
            (grid[y, x] && !grid[y, x + 1] && grid[y, x + 2] && grid[y, x + 3] && grid[y, x + 4] && !grid[y, x + 5] && grid[y, x + 6] &&
             !grid[y, x + 7] && !grid[y, x + 8] && !grid[y, x + 9] && !grid[y, x + 10]) ||
            (!grid[y, x] && !grid[y, x + 1] && !grid[y, x + 2] && !grid[y, x + 3] &&
             grid[y, x + 4] && !grid[y, x + 5] && grid[y, x + 6] && grid[y, x + 7] && grid[y, x + 8] && !grid[y, x + 9] && grid[y, x + 10]);

        static bool IsFinderLikeCol(bool[,] grid, int x, int y) =>
            (grid[y, x] && !grid[y + 1, x] && grid[y + 2, x] && grid[y + 3, x] && grid[y + 4, x] && !grid[y + 5, x] && grid[y + 6, x] &&
             !grid[y + 7, x] && !grid[y + 8, x] && !grid[y + 9, x] && !grid[y + 10, x]) ||
            (!grid[y, x] && !grid[y + 1, x] && !grid[y + 2, x] && !grid[y + 3, x] &&
             grid[y + 4, x] && !grid[y + 5, x] && grid[y + 6, x] && grid[y + 7, x] && grid[y + 8, x] && !grid[y + 9, x] && grid[y + 10, x]);
    }

    private static void PlaceFinder(bool[,] modules, bool[,] isFunction, int x0, int y0)
    {
        int n = modules.GetLength(0);
        for (int dy = -1; dy <= 7; dy++)
        {
            for (int dx = -1; dx <= 7; dx++)
            {
                int x = x0 + dx, y = y0 + dy;
                if (x < 0 || x >= n || y < 0 || y >= n) continue;
                bool dark = dx is >= 0 and <= 6 && dy is >= 0 and <= 6 &&
                    (dx is 0 or 6 || dy is 0 or 6 || (dx is >= 2 and <= 4 && dy is >= 2 and <= 4));
                SetFunction(modules, isFunction, x, y, dark);
            }
        }
    }

    private static void SetFunction(bool[,] modules, bool[,] isFunction, int x, int y, bool dark)
    {
        modules[y, x] = dark;
        isFunction[y, x] = true;
    }

    private static void AppendBits(List<bool> bits, int value, int length)
    {
        for (int i = length - 1; i >= 0; i--)
            bits.Add(((value >> i) & 1) != 0);
    }

    private static byte[] ComputeReedSolomon(byte[] data, int degree)
    {
        byte[] gen = new byte[degree];
        gen[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                gen[j] = GfMultiply(gen[j], root);
                if (j + 1 < degree)
                    gen[j] ^= gen[j + 1];
            }
            root = GfMultiply(root, 0x02);
        }

        byte[] result = new byte[degree];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, degree - 1);
            result[degree - 1] = 0;
            for (int j = 0; j < degree; j++)
                result[j] ^= GfMultiply(gen[j], factor);
        }
        return result;
    }

    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }
}
