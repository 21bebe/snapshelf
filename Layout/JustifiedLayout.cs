using Snapshelf.Services;

namespace Snapshelf.Layout;

public abstract class LayoutRow
{
    public double Top;
    public double Height;
    public int HeaderIndex;
}

public sealed class HeaderRow : LayoutRow
{
    public string Text = "";
}

public sealed class PhotoRow : LayoutRow
{
    public PhotoItem[] Items = [];
    public double[] Xs = [];
    public double[] Widths = [];
}

/// <summary>
/// Packs photos into rows of equal height that fill the width exactly,
/// keeping each photo's shape (like Google Photos). One header per day.
/// </summary>
public static class JustifiedLayout
{
    // Very tall or very wide images are cropped to this range so rows stay usable.
    private static double ClampAspect(double a) => Math.Clamp(a, 0.45, 4.0);

    public static List<LayoutRow> Build(IReadOnlyList<PhotoItem> items, double width, double targetHeight,
        double gap, double headerHeight, bool groupByDay, Func<DateTime, string> formatDay, out double totalHeight)
    {
        var rows = new List<LayoutRow>();
        double y = groupByDay ? 0 : 8;
        int i = 0;
        var buffer = new List<PhotoItem>();

        while (i < items.Count)
        {
            int headerIndex = -1;
            int start = i;
            if (groupByDay)
            {
                var day = items[i].Date.Date;
                headerIndex = rows.Count;
                rows.Add(new HeaderRow { Top = y, Height = headerHeight, Text = formatDay(day), HeaderIndex = headerIndex });
                y += headerHeight;
                while (i < items.Count && items[i].Date.Date == day) i++;
            }
            else
            {
                i = items.Count; // one continuous block, no date headers
            }

            buffer.Clear();
            double sumAspect = 0;
            for (int k = start; k < i; k++)
            {
                var item = items[k];
                buffer.Add(item);
                sumAspect += ClampAspect(item.Aspect);
                double rowWidth = sumAspect * targetHeight + gap * (buffer.Count - 1);
                if (rowWidth >= width)
                {
                    double h = (width - gap * (buffer.Count - 1)) / sumAspect;
                    Emit(h, justify: true);
                    buffer.Clear();
                    sumAspect = 0;
                }
            }
            if (buffer.Count > 0) Emit(targetHeight, justify: false);

            void Emit(double h, bool justify)
            {
                var row = new PhotoRow
                {
                    Top = y,
                    Height = h,
                    HeaderIndex = headerIndex,
                    Items = buffer.ToArray(),
                    Xs = new double[buffer.Count],
                    Widths = new double[buffer.Count],
                };
                double x = 0;
                for (int n = 0; n < buffer.Count; n++)
                {
                    row.Xs[n] = x;
                    row.Widths[n] = ClampAspect(buffer[n].Aspect) * h;
                    x += row.Widths[n] + gap;
                }
                if (justify) row.Widths[^1] = width - row.Xs[^1]; // remove rounding error at the right edge
                rows.Add(row);
                y += h + gap;
            }
        }

        totalHeight = y;
        return rows;
    }
}
