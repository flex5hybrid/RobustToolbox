using System;
using System.Collections.Generic;
using Robust.Shared.GameObjects;

namespace Robust.Client.Infrastructure;

/// <summary>Client projection keyed by entity UID. Dense row numbers may change on removal.</summary>
internal sealed class PagedEntityTable<T> where T : struct
{
    private const int PageShift = 8;
    private const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;

    private readonly int _rowLimit;
    private readonly int _pageLimit;
    private readonly Dictionary<int, Page> _pages = new();
    private readonly List<(EntityUid Uid, T Data)> _rows = new();

    private sealed class Page
    {
        // Zero denotes an absent entity.
        public readonly int[] Rows = new int[PageSize];
        public int Used;
    }

    public PagedEntityTable(int rowLimit, int pageLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageLimit);
        _rowLimit = rowLimit;
        _pageLimit = pageLimit;
    }

    public int Count => _rows.Count;

    public bool TryGet(EntityUid uid, out T data)
    {
        if (_pages.TryGetValue(uid.Id >> PageShift, out var page))
        {
            var row = page.Rows[uid.Id & PageMask] - 1;
            if (row >= 0)
            {
                data = _rows[row].Data;
                return true;
            }
        }

        data = default;
        return false;
    }

    public bool TryReadRow(EntityUid uid, int row, out T data)
    {
        if ((uint) row < (uint) _rows.Count && _rows[row].Uid == uid)
        {
            data = _rows[row].Data;
            return true;
        }

        data = default;
        return false;
    }

    public bool TryWriteRow(EntityUid uid, int row, T data)
    {
        if ((uint) row >= (uint) _rows.Count || _rows[row].Uid != uid)
            return false;

        _rows[row] = (uid, data);
        return true;
    }

    /// <summary>A full table leaves the caller's ECS path available as a fallback.</summary>
    public bool TrySet(EntityUid uid, T data) => TrySet(uid, data, out _);

    public bool TrySet(EntityUid uid, T data, out int row)
    {
        var pageId = uid.Id >> PageShift;
        var offset = uid.Id & PageMask;
        if (_pages.TryGetValue(pageId, out var page))
        {
            var previous = page.Rows[offset] - 1;
            if (previous >= 0)
            {
                _rows[previous] = (uid, data);
                row = previous;
                return true;
            }
        }

        row = -1;
        if (_rows.Count >= _rowLimit || (page == null && _pages.Count >= _pageLimit))
            return false;

        if (page == null)
        {
            page = new Page();
            _pages.Add(pageId, page);
        }

        if (_rows.Count == _rows.Capacity)
        {
            var grown = (int) Math.Min(_rowLimit, Math.Max(4L, (long) _rows.Capacity * 2));
            _rows.Capacity = grown;
        }

        row = _rows.Count;
        _rows.Add((uid, data));
        page.Rows[offset] = _rows.Count;
        page.Used++;
        return true;
    }

    public bool Remove(EntityUid uid)
    {
        var pageId = uid.Id >> PageShift;
        var offset = uid.Id & PageMask;
        if (!_pages.TryGetValue(pageId, out var page))
            return false;

        var row = page.Rows[offset] - 1;
        if (row < 0)
            return false;

        var last = _rows.Count - 1;
        if (row != last)
        {
            var moved = _rows[last];
            _rows[row] = moved;
            _pages[moved.Uid.Id >> PageShift].Rows[moved.Uid.Id & PageMask] = row + 1;
        }

        _rows.RemoveAt(last);
        page.Rows[offset] = 0;
        if (--page.Used == 0)
            _pages.Remove(pageId);

        return true;
    }

    public void Clear()
    {
        _rows.Clear();
        _rows.TrimExcess();
        _pages.Clear();
        _pages.TrimExcess();
    }
}
