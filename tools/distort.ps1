param([string]$File, [double]$DelayMs)
# Harmonic orders and broadband buzz under a 10 Hz-1 kHz log sweep, from a saved mono float WAV.
# Tracks k x the sweep's own phase, so each order is separated from the others. Half-integer orders = floor.
if (-not ('Distort' -as [type])) {
Add-Type -TypeDefinition @"
using System;
using System.IO;
public static class Distort {
  const double F1 = 10, F2 = 1000, S = 8.0, Pre = 0.3;
  static readonly double L = S / Math.Log(F2 / F1);
  public static float[] ReadWav(string path, out int rate) {
    var b = File.ReadAllBytes(path); rate = 0; int pos = 12; int ch = 1;
    while (pos + 8 <= b.Length) {
      string id = System.Text.Encoding.ASCII.GetString(b, pos, 4); int len = BitConverter.ToInt32(b, pos + 4);
      if (id == "fmt ") { ch = BitConverter.ToInt16(b, pos + 10); rate = BitConverter.ToInt32(b, pos + 12); }
      if (id == "data") { int n = len / 4 / ch; var x = new float[n]; for (int i = 0; i < n; i++) x[i] = BitConverter.ToSingle(b, pos + 8 + i * 4 * ch); return x; }
      pos += 8 + len + (len & 1);
    }
    throw new Exception("no data");
  }
  public static double TimeOf(double f, double delay) { return delay + Pre + L * Math.Log(f / F1); }
  // Amplitude (linear) of order k at the moment the sweep passes f0; best of +-8 Hz around it (late room energy).
  public static double Order(float[] x, int rate, double f0, double k, double delay) {
    int c = (int)(TimeOf(f0, delay) * rate), h = (int)(0.125 * rate);
    if (c - h < 0 || c + h >= x.Length) return double.NaN;
    double best = 0;
    for (double df = -8; df <= 8; df += 1) {
      double re = 0, im = 0, sw = 0;
      for (int i = c - h; i <= c + h; i++) {
        double t = (double)i / rate, tau = t - delay - Pre;
        double w = 0.5 + 0.5 * Math.Cos(Math.PI * (i - c) / h);
        double ph = k * 2 * Math.PI * F1 * L * (Math.Exp(tau / L) - 1) + 2 * Math.PI * df * t;
        re += w * x[i] * Math.Cos(ph); im -= w * x[i] * Math.Sin(ph); sw += w;
      }
      best = Math.Max(best, 2 * Math.Sqrt(re * re + im * im) / sw);
    }
    return best;
  }
  static void Biquad(double[] x, int rate, double f0, bool high) {
    double w = 2 * Math.PI * f0 / rate, cs = Math.Cos(w), al = Math.Sin(w) / (2 * 0.7071), a0 = 1 + al;
    double b0 = (high ? (1 + cs) / 2 : (1 - cs) / 2) / a0, b1 = (high ? -(1 + cs) : (1 - cs)) / a0, b2 = b0, a1 = -2 * cs / a0, a2 = (1 - al) / a0;
    double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
    for (int i = 0; i < x.Length; i++) { double v = x[i], y = b0 * v + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2; x2 = x1; x1 = v; y2 = y1; y1 = y; x[i] = y; }
  }
  public static double[] BandPass(float[] x, int rate, double lo, double hi) {
    var y = new double[x.Length]; for (int i = 0; i < y.Length; i++) y[i] = x[i];
    for (int p = 0; p < 2; p++) { Biquad(y, rate, lo, true); Biquad(y, rate, hi, false); }
    return y;
  }
  public static double Rms(double[] y, int a, int b) { double s = 0; for (int i = a; i < b; i++) s += y[i] * y[i]; return 10 * Math.Log10(s / Math.Max(1, b - a) + 1e-30); }
}
"@
}
$rate = 0; $x = [Distort]::ReadWav($File, [ref]$rate); $d = $DelayMs / 1000
function ConvertTo-Db([double]$v) { 20 * [math]::Log10([math]::Max($v, 1e-12)) }
"$([IO.Path]::GetFileName($File)): delay $DelayMs ms"
"  f0   fund dBFS |  H2    H3    H4    H5  | H6-H15 | floor(per order)   (dB re fundamental, as the mic hears it)"
foreach ($f in 25,30,35,40,45,50,55,60,65,70,80,90) {
  $a1 = [Distort]::Order($x, $rate, $f, 1, $d)
  $h = 2..15 | ForEach-Object { [Distort]::Order($x, $rate, $f, $_, $d) }
  $n = 2.5,3.5,4.5,5.5,7.5,9.5,11.5,13.5 | ForEach-Object { [Distort]::Order($x, $rate, $f, $_, $d) }
  $fl = [math]::Sqrt((($n | ForEach-Object { $_ * $_ }) | Measure-Object -Average).Average)
  $hi = [math]::Sqrt((($h[4..13] | ForEach-Object { $_ * $_ }) | Measure-Object -Sum).Sum)
  $r = ConvertTo-Db $a1
  "{0,4:N0}   {1,7:N1}   | {2,5:N1} {3,5:N1} {4,5:N1} {5,5:N1} | {6,6:N1} | {7,6:N1}" -f $f, $r, ((ConvertTo-Db $h[0])-$r), ((ConvertTo-Db $h[1])-$r), ((ConvertTo-Db $h[2])-$r), ((ConvertTo-Db $h[3])-$r), ((ConvertTo-Db $hi)-$r), ((ConvertTo-Db $fl)-$r)
}
foreach ($band in @(@(500,2000), @(2000,8000))) {
  $y = [Distort]::BandPass($x, $rate, $band[0], $band[1])
  $t0 = [Distort]::TimeOf(10, $d)
  $quiet = [Distort]::Rms($y, [int](0.25*$rate), [int](($t0-0.1)*$rate))
  $parts = foreach ($seg in @(@(20,30), @(30,40), @(40,50), @(50,60), @(60,70), @(70,90), @(90,130))) {
    $v = [Distort]::Rms($y, [int]([Distort]::TimeOf($seg[0],$d)*$rate), [int]([Distort]::TimeOf($seg[1],$d)*$rate))
    "{0}-{1}: {2:+0.0;-0.0}" -f $seg[0], $seg[1], ($v-$quiet)
  }
  "  buzz band {0}-{1} Hz, dB above the quiet before the sweep ({2:N1} dBFS), by sweep frequency: {3}" -f $band[0], $band[1], $quiet, ($parts -join '  ')
}
