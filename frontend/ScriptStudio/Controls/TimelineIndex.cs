using System;
using System.Collections.Generic;
using MFAAvalonia.ViewModels.Pages;

namespace MFAAvalonia.Controls;

/// <summary>Immutable timing snapshot between edits. Query in milliseconds, including
/// long holds that started before the viewport, then restore document paint order.</summary>
internal sealed class TimelineIndex
{
    private const int Block = 32;
    private readonly record struct Span(double Start, double End, int Ordinal);
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private readonly List<Span> _ordered = new();
    private readonly List<double> _maxEnd = new();
    private readonly List<int> _results = new();
    private bool _sorted;
    private int _leaves;
    public bool Contains(string id) => _ids.ContainsKey(id);

    public void Build(IReadOnlyList<StudioOperation> items)
    {
        _ids.Clear(); _ordered.Clear(); _maxEnd.Clear(); _results.Clear();
        _sorted = true;
        for (int n = 0; n < items.Count; n++)
        {
            var item = items[n];
            _ids[item.Id] = n;
            var start = item.Start;
            if (n != 0 && start < _ordered[n - 1].Start) _sorted = false;
            _ordered.Add(new(start, start + item.Duration, n));
        }
        if (!_sorted) _ordered.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        _leaves = 1;
        while (_leaves * Block < items.Count) _leaves *= 2;
        for (int i = 0; i < 2 * _leaves; i++) _maxEnd.Add(double.NegativeInfinity);
        for (int i = 0; i < _ordered.Count; i++)
        {
            int leaf = _leaves + i / Block;
            _maxEnd[leaf] = Math.Max(_maxEnd[leaf], _ordered[i].End);
        }
        for (int i = _leaves - 1; i > 0; i--)
            _maxEnd[i] = Math.Max(_maxEnd[i * 2], _maxEnd[i * 2 + 1]);
    }

    public List<int> Query(double start, double end, double offset = 0, string? resized = null)
    {
        _results.Clear();
        if (_ordered.Count == 0) return _results;
        Collect(1, 0, _leaves * Block, start, end);
        // A group drag can move a previously invisible item into view. Query
        // its source interval too instead of iterating the whole selection.
        if (offset != 0) Collect(1, 0, _leaves * Block, start - offset, end - offset);
        if (resized != null && _ids.TryGetValue(resized, out var ordinal)) _results.Add(ordinal);
        if (!_sorted || offset != 0 || resized != null)
        {
            _results.Sort();
            if (offset != 0 || resized != null)
            {
                int n = 0;
                for (int i = 0; i < _results.Count; i++)
                    if (n == 0 || _results[n - 1] != _results[i]) _results[n++] = _results[i];
                _results.RemoveRange(n, _results.Count - n);
            }
        }
        return _results;
    }

    private void Collect(int node, int first, int limit, double start, double end)
    {
        if (first >= _ordered.Count || _ordered[first].Start > end || _maxEnd[node] < start) return;
        if (limit - first > Block)
        {
            int middle = (first + limit) / 2;
            Collect(node * 2, first, middle, start, end);
            Collect(node * 2 + 1, middle, limit, start, end);
            return;
        }
        for (int i = first; i < limit && i < _ordered.Count; i++)
        {
            var span = _ordered[i];
            if (span.Start > end) break;
            if (span.End >= start) _results.Add(span.Ordinal);
        }
    }
}
