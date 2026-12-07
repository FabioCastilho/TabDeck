using System.Diagnostics;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// TabDeck: warns when the panel's battery is in trouble. A tablet on a USB 2.0 port gets only 500 mA, and with the
/// screen bright and the panel busy it can drain while plugged in without anyone noticing. Reads the level the phone
/// already reports every half minute (<see cref="ChargeGuard.LastReport"/>) and shows a notice on the panel and on
/// this computer (notify-send) when:
///   - it has lost <see cref="DrainPoints"/> points in the last <see cref="DrainWindowMs"/> while plugged in all along;
///   - it is unplugged and at or below <see cref="LowLevel"/> %.
/// Each warning is given once and re-armed when the battery recovers. Kept in its own file (not part of PhoneBox).
/// </summary>
public sealed class TabletBatteryWatch(PushStore push, ILogger<TabletBatteryWatch> log) : BackgroundService
{
    private const int DrainPoints = 3;
    private const long DrainWindowMs = 45 * 60_000;
    private const int LowLevel = 15;
    private const int LowRearm = 25;
    private const long StaleMs = 3 * 60_000;

    private readonly List<(long At, int Level)> _plugged = [];   // readings since it was last plugged in
    private bool _drainWarned, _lowWarned;
    private int _drainLow;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { Check(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
            catch (Exception ex) { log.LogWarning("tablet battery watch: {Msg}", ex.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private void Check(long now)
    {
        var r = ChargeGuard.LastReport;
        if (r is null || now - r.At > StaleMs) { _plugged.Clear(); return; }

        if (!r.Plugged)
        {
            _plugged.Clear();
            _drainWarned = false;
            if (r.Level <= LowLevel && !_lowWarned)
            {
                _lowWarned = true;
                Warn("Bateria do tablet baixa", $"{r.Level}% e fora da tomada. Ligue o cabo.", "error");
            }
        }
        else
        {
            if (r.Level >= LowRearm) _lowWarned = false;
            if (_plugged.Count == 0 || _plugged[^1].At != r.At) _plugged.Add((r.At, r.Level));
            _plugged.RemoveAll(x => now - x.At > DrainWindowMs);
            var peak = _plugged.Max(x => x.Level);
            if (!_drainWarned && peak - r.Level >= DrainPoints)
            {
                _drainWarned = true;
                _drainLow = r.Level;
                Warn("Tablet descarregando no cabo",
                    $"Caiu de {peak}% para {r.Level}% mesmo ligado. A porta USB não dá conta: baixe o brilho ou deixe o painel numa página mais leve.",
                    "warn");
            }
            // charging again (2 points above the lowest since the warning): a new drain warns again
            if (_drainWarned)
            {
                _drainLow = Math.Min(_drainLow, r.Level);
                if (r.Level >= _drainLow + 2) { _drainWarned = false; _plugged.Clear(); _plugged.Add((r.At, r.Level)); }
            }
        }
    }

    private void Warn(string title, string text, string level)
    {
        log.LogWarning("tablet battery: {Title}: {Text}", title, text);
        push.Emit("notify", JsonSerializer.SerializeToElement(new { title, text, level, vibrate = true, seconds = 20 }));
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var psi = new ProcessStartInfo("notify-send") { UseShellExecute = false };
            foreach (var a in (string[])["-a", "TabDeck", "-i", "battery-caution", title, text]) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { } // no notify-send: the panel notice is enough
    }
}
