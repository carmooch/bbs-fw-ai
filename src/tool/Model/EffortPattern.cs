using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BBSFW.Model
{
	public class EffortPatternChunk
	{
		public int LearnedRevolutions;
		public int LearnedV2wX10;
		public int Alignment;		// 0xff = not found since power-on
		public int First;
		public ushort[] Shares;
	}

	// The pedal sensor pattern effort sensing learned (firmware effort.c): for
	// each of the 96 segments between PAS edges in a crank turn, its share of
	// the turn. An even sensor would give 3.75 degrees each; the magnets'
	// spacing and the two channels' duty and phase make them uneven, which
	// the firmware subtracts before it looks for the rider's wobble.
	public class EffortPattern
	{
		public const int Segments = 96;
		public const int SegmentsPerPulse = 4;		// both edges of both channels
		public const int Pulses = Segments / SegmentsPerPulse;
		private const double ShareScale = 1 << 20;	// shares are 1/2^20ths of a turn

		public int LearnedRevolutions { get; private set; }
		public double LearnedV2w { get; private set; }
		public int Alignment { get; private set; }
		public ushort[] Shares { get; private set; }

		public bool Learned => LearnedRevolutions > 0;
		public bool Complete => LearnedRevolutions >= 200;	// LEARN_REVS
		public bool Aligned => Alignment != 0xff;

		// each segment in degrees of crank turn
		public double[] Degrees => Shares.Select(s => s * 360.0 / ShareScale).ToArray();

		// Reads the whole pattern, 10 segments per request. Null if the firmware
		// doesn't know the command (older than this tool).
		public static async Task<EffortPattern> Read(BbsfwConnection conn, TimeSpan timeout)
		{
			var p = new EffortPattern { Shares = new ushort[Segments] };
			for (int first = 0; first < Segments; first += BbsfwConnection.EffortPatternSharesPerRead)
			{
				var r = await conn.ReadEffortPattern(first, timeout);
				if (r.Timeout)
				{
					return null;
				}
				var chunk = r.Result;
				p.LearnedRevolutions = chunk.LearnedRevolutions;
				p.LearnedV2w = chunk.LearnedV2wX10 / 10.0;
				p.Alignment = chunk.Alignment;
				for (int i = 0; i < chunk.Shares.Length && chunk.First + i < Segments; ++i)
				{
					p.Shares[chunk.First + i] = chunk.Shares[i];
				}
			}
			return p;
		}

		public static EffortPattern FromShares(ushort[] shares, int revolutions = 200, double v2w = 0, int alignment = 0xff)
		{
			return new EffortPattern { Shares = shares, LearnedRevolutions = revolutions, LearnedV2w = v2w, Alignment = alignment };
		}

		// --- what it says about the sensor ---

		// A pulse is one magnet's pitch, 15 degrees if the magnets were even:
		// four segments in a row span one, wherever they start.
		public double[] PulseDegrees
		{
			get
			{
				var d = Degrees;
				return Enumerable.Range(0, Pulses).Select(p => d.Skip(p * SegmentsPerPulse).Take(SegmentsPerPulse).Sum()).ToArray();
			}
		}

		// The four segments within a pulse, averaged over the turn: how the two
		// channels' edges split each magnet pitch (3.75 degrees each if their
		// duty were 50% and phase 90 degrees).
		public double[] PhaseDegrees
		{
			get
			{
				var d = Degrees;
				return Enumerable.Range(0, SegmentsPerPulse).Select(k => Enumerable.Range(0, Pulses).Average(p => d[p * SegmentsPerPulse + k])).ToArray();
			}
		}

		public double TotalDegrees => Degrees.Sum();

		// How far the magnets are from even: RMS and largest of the pulses' error
		public double MagnetRmsDegrees => Rms(PulseDegrees.Select(x => x - 15.0));
		public double MagnetMaxDegrees => PulseDegrees.Max(x => Math.Abs(x - 15.0));

		// How far each segment is from what the magnets and the channels'
		// split predict: the part only learning can know
		public double ResidualRmsDegrees
		{
			get
			{
				var d = Degrees;
				var pulse = PulseDegrees;
				var phase = PhaseDegrees;
				return Rms(Enumerable.Range(0, Segments).Select(q => d[q] - pulse[q / SegmentsPerPulse] * phase[q % SegmentsPerPulse] / 15.0));
			}
		}

		// The speed it was learned at, for a given cadence (v^2 w = stored)
		public double LearnedKphAt(double cadenceRpm)
		{
			double w = cadenceRpm * 2 * Math.PI / 60;
			return LearnedV2w > 0 && w > 0 ? Math.Sqrt(LearnedV2w / w) * 3.6 : 0;
		}

		private static double Rms(IEnumerable<double> xs)
		{
			var a = xs.ToArray();
			return a.Length == 0 ? 0 : Math.Sqrt(a.Sum(x => x * x) / a.Length);
		}

		// --- against a fresh capture of the sensor ---

		public class Match
		{
			public int Rotation;				// capture segment 0 = pattern segment Rotation
			public double RmsDegrees;			// capture against the pattern there
			public double SecondBestRmsDegrees;	// at the next best rotation
			public double CaptureJitterDegrees;	// the capture's own noise, per segment
			public double PatternSpreadDegrees;	// the pattern against an even sensor
		}

		// The capture's pattern (each segment's share of its turn, from the
		// capture's first segment) matched at every rotation.
		public Match Compare(double[] capturePattern, double captureJitterPercent)
		{
			var learned = Degrees;
			var cap = capturePattern.Select(s => s * 360).ToArray();
			var errs = new double[Segments];
			for (int r = 0; r < Segments; ++r)
			{
				errs[r] = Rms(Enumerable.Range(0, Segments).Select(k => cap[k] - learned[(k + r) % Segments]));
			}
			int best = Array.IndexOf(errs, errs.Min());
			// the next best rotation that isn't the best one's neighbour
			double second = Enumerable.Range(0, Segments)
				.Where(r => Math.Min((r - best + Segments) % Segments, (best - r + Segments) % Segments) > 1)
				.Min(r => errs[r]);
			return new Match
			{
				Rotation = best,
				RmsDegrees = errs[best],
				SecondBestRmsDegrees = second,
				CaptureJitterDegrees = 3.75 * captureJitterPercent / 100,
				PatternSpreadDegrees = Rms(learned.Select(x => x - 3.75)),
			};
		}

		public static string MatchVerdict(Match m)
		{
			if (m.PatternSpreadDegrees < 0.02)
			{
				return "The learned pattern is almost perfectly even, so there's nothing distinctive to match.";
			}
			if (m.RmsDegrees < m.PatternSpreadDegrees * 0.35 && m.SecondBestRmsDegrees > m.RmsDegrees * 1.5)
			{
				return "Matches: the sensor turns the way the learned pattern says, and the crank's position is clear-cut.";
			}
			if (m.RmsDegrees < m.PatternSpreadDegrees * 0.6)
			{
				return "Roughly matches: the pattern is recognisable in the capture, but with more difference than the capture's noise explains.";
			}
			return "Doesn't match: the sensor now turns differently from the learned pattern. A stale or spoilt pattern " +
				"would make the effort reading jump around; relearning it (reset-effort, then a fast ride) is worth trying.";
		}

		public string Summary(Match match = null)
		{
			var c = CultureInfo.InvariantCulture;
			var sb = new StringBuilder();
			if (!Learned)
			{
				sb.Append("Nothing learned yet: the pattern is learned on a fast, light ride (20 km/h or more, 60 rpm or more, a tall gear, no throttle).");
				return sb.ToString();
			}
			sb.AppendLine(string.Format(c, "Learned over {0} crank turns{1}", LearnedRevolutions >= 65535 ? "65535+" : LearnedRevolutions.ToString(c),
				Complete ? " (complete: 200 needed)" : $" ({Math.Min(99, LearnedRevolutions / 2)}% of the 200 needed)"));
			if (LearnedV2w > 0)
			{
				sb.AppendLine(string.Format(c, "Learned at about {0:0} km/h at 70 rpm, or {1:0} km/h at 90 rpm (the firmware keeps speed^2 x cadence: {2:0.0})",
					LearnedKphAt(70), LearnedKphAt(90), LearnedV2w));
			}
			sb.AppendLine(Aligned
				? string.Format(c, "Crank position found since power-on (pattern offset {0})", Alignment)
				: "Crank position not found yet since power-on (it's found within a few turns of riding)");
			sb.AppendLine(string.Format(c, "Whole turn: {0:0.00} degrees (should be 360)", TotalDegrees));
			sb.AppendLine(string.Format(c, "Magnet spacing: {0:0.00} degrees RMS off even, worst {1:0.00} degrees (of 15 per magnet)", MagnetRmsDegrees, MagnetMaxDegrees));
			var ph = PhaseDegrees;
			sb.AppendLine(string.Format(c, "Channel split within a magnet: {0:0.00} / {1:0.00} / {2:0.00} / {3:0.00} degrees (even: 3.75 each)", ph[0], ph[1], ph[2], ph[3]));
			sb.AppendLine(string.Format(c, "Segment detail beyond that: {0:0.000} degrees RMS", ResidualRmsDegrees));
			sb.AppendLine();
			sb.AppendLine("Each magnet's pitch against an even 15 degrees (one row per magnet, | = 15.00):");
			sb.Append(PulseChart());
			if (match != null)
			{
				sb.AppendLine();
				sb.AppendLine(string.Format(c, "Against a fresh capture: {0:0.000} degrees RMS per segment at the best position " +
					"(next best position {1:0.000}; the capture's own noise about {2:0.000}; the pattern's spread {3:0.000})",
					match.RmsDegrees, match.SecondBestRmsDegrees, match.CaptureJitterDegrees, match.PatternSpreadDegrees));
				sb.Append(MatchVerdict(match));
			}
			return sb.ToString().TrimEnd();
		}

		private string PulseChart()
		{
			var c = CultureInfo.InvariantCulture;
			var pulses = PulseDegrees;
			double span = Math.Max(0.05, pulses.Max(x => Math.Abs(x - 15)));
			const int half = 24;
			var sb = new StringBuilder();
			for (int p = 0; p < Pulses; ++p)
			{
				double dev = pulses[p] - 15;
				int n = (int)Math.Round(Math.Abs(dev) / span * half);
				string left = dev < 0 ? new string(' ', half - n) + new string('#', n) : new string(' ', half);
				string right = dev > 0 ? new string('#', n) + new string(' ', half - n) : new string(' ', half);
				sb.AppendLine(string.Format(c, "{0,2}  {1}|{2}  {3:+0.00;-0.00; 0.00}", p + 1, left, right, dev));
			}
			return sb.ToString();
		}

		public string ToCsv()
		{
			var c = CultureInfo.InvariantCulture;
			var sb = new StringBuilder();
			sb.AppendLine("segment,share_2pow20,degrees");
			var d = Degrees;
			for (int q = 0; q < Segments; ++q)
			{
				sb.AppendLine(string.Format(c, "{0},{1},{2:0.0000}", q, Shares[q], d[q]));
			}
			return sb.ToString();
		}

		// A ring of 96 bars: each segment's length against an even 3.75 degrees,
		// outwards longer, inwards shorter (exaggerated to be visible). With a
		// capture matched against it, the capture as a line over the bars.
		public string ToSvg(double[] capturePattern = null, Match match = null)
		{
			var c = CultureInfo.InvariantCulture;
			const double size = 640, cx = size / 2, cy = size / 2 + 20, r0 = 200;
			var d = Degrees;
			double span = Math.Max(0.02, d.Max(x => Math.Abs(x - 3.75)));
			double gain = 90 / span;
			var sb = new StringBuilder();
			sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {size} {size + 40}\" width=\"{size}\" height=\"{size + 40}\" font-family=\"Segoe UI, sans-serif\">");
			sb.AppendLine($"<rect width=\"100%\" height=\"100%\" fill=\"#f7f9f8\"/>");
			sb.AppendLine("<text x=\"24\" y=\"34\" font-size=\"20\" font-weight=\"700\" fill=\"#14211f\">Learned pedal sensor pattern</text>");
			sb.AppendLine(string.Format(c, "<text x=\"24\" y=\"58\" font-size=\"13\" fill=\"#5a6966\">96 segments of a crank turn against an even 3.75° (circle). Outwards = longer. Full bar = {0:0.00}° off.</text>", span));
			sb.AppendLine(string.Format(c, "<circle cx=\"{0}\" cy=\"{1}\" r=\"{2}\" fill=\"none\" stroke=\"#cdd7d5\" stroke-width=\"1.5\"/>", cx, cy, r0));
			for (int q = 0; q < Segments; ++q)
			{
				double a = (q + 0.5) / Segments * 2 * Math.PI;
				double r1 = r0 + (d[q] - 3.75) * gain;
				string colour = (q / SegmentsPerPulse) % 2 == 0 ? "#0d8a7f" : "#4fb3a8";
				sb.AppendLine(string.Format(c, "<line x1=\"{0:0.0}\" y1=\"{1:0.0}\" x2=\"{2:0.0}\" y2=\"{3:0.0}\" stroke=\"{4}\" stroke-width=\"7\" stroke-linecap=\"butt\"/>",
					cx + Math.Sin(a) * r0, cy - Math.Cos(a) * r0, cx + Math.Sin(a) * r1, cy - Math.Cos(a) * r1, colour));
			}
			if (capturePattern != null && match != null)
			{
				var pts = new List<string>();
				for (int k = 0; k < Segments; ++k)
				{
					int q = (k + match.Rotation) % Segments;
					double a = (q + 0.5) / Segments * 2 * Math.PI;
					double r1 = r0 + (capturePattern[k] * 360 - 3.75) * gain;
					pts.Add(string.Format(c, "{0:0.0},{1:0.0}", cx + Math.Sin(a) * r1, cy - Math.Cos(a) * r1));
				}
				sb.AppendLine($"<polygon points=\"{string.Join(" ", pts)}\" fill=\"none\" stroke=\"#d2511f\" stroke-width=\"1.8\" stroke-linejoin=\"round\"/>");
				sb.AppendLine("<text x=\"24\" y=\"" + (size + 26) + "\" font-size=\"13\" fill=\"#d2511f\">Orange line: a fresh capture of the sensor, at its best-matching position.</text>");
			}
			sb.AppendLine(string.Format(c, "<text x=\"{0}\" y=\"{1}\" font-size=\"13\" fill=\"#5a6966\" text-anchor=\"middle\">{2} turns learned</text>", cx, cy + 5, LearnedRevolutions));
			sb.AppendLine("</svg>");
			return sb.ToString();
		}
	}
}
