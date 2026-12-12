using System.Globalization;
using SeatHold.Core;

namespace SeatHold.LoadDemo;

internal sealed record DemoOptions(Uri? Api, int Buyers, int LateBuyers, int Rows, int PerRow, int Seed)
{
    public static DemoOptions Parse(string[] args)
    {
        var o = new DemoOptions(null, Buyers: 1000, LateBuyers: 300, Rows: 10, PerRow: 10, Seed: 42);
        for (var i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{flag} needs a value");
            int Int()
            {
                var raw = Next();
                return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new ArgumentException($"invalid integer '{raw}' for {flag}");
            }
            Uri ParseUri()
            {
                var raw = Next();
                return Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                    ? uri
                    : throw new ArgumentException($"invalid URL '{raw}' for {flag}");
            }

            o = flag switch
            {
                "--api" => o with { Api = ParseUri() },
                "--buyers" => o with { Buyers = Int() },
                "--late-buyers" => o with { LateBuyers = Int() },
                "--rows" => o with { Rows = Int() },
                "--per-row" => o with { PerRow = Int() },
                "--seed" => o with { Seed = Int() },
                var other => throw new ArgumentException(
                    $"don't know '{other}'. Options: --api URL --buyers N --late-buyers N --rows N --per-row N --seed N"),
            };
        }
        if (o.Buyers < 0)
        {
            throw new ArgumentException("--buyers must be 0 or greater");
        }
        if (o.LateBuyers < 0)
        {
            throw new ArgumentException("--late-buyers must be 0 or greater");
        }
        if (o.Rows < 1)
        {
            throw new ArgumentException("--rows must be at least 1");
        }
        if (o.PerRow < 1)
        {
            throw new ArgumentException("--per-row must be at least 1");
        }
        return o;
    }
}

internal static class SeatMapPrinter
{
    public static void Print(IReadOnlyList<(string Seat, SeatStatus Status)> map)
    {
        Console.WriteLine();
        foreach (var row in map.GroupBy(s => SeatIds.RowOf(s.Seat)))
        {
            var cells = row.Select(s => s.Status switch
            {
                SeatStatus.Available => '.',
                SeatStatus.Held => 'h',
                _ => '#',
            });
            Console.WriteLine($"  {row.Key,-2} {string.Join(' ', cells)}");
        }
        Console.WriteLine(
            $"     free {map.Count(s => s.Status == SeatStatus.Available)}, " +
            $"held {map.Count(s => s.Status == SeatStatus.Held)}, " +
            $"sold {map.Count(s => s.Status == SeatStatus.Sold)}   (. free, h held, # sold)");
        Console.WriteLine();
    }
}
