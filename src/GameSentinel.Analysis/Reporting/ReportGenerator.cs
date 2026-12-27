using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using GameSentinel.Analysis.Diagnostics;
using GameSentinel.Core.Models;

namespace GameSentinel.Analysis.Reporting;

public record GeneratedReportFiles(
    string OutputDirectory,
    string HtmlPath,
    string MarkdownPath,
    string JsonPath,
    string CsvPath);

public sealed class ReportGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static string DefaultReportsRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameSentinel", "Reports");

    public GeneratedReportFiles Generate(DiagnosticReportData report, string? customOutputDirectory = null)
    {
        var session = report.Session;
        var folderName = $"{DateTime.Now:yyyyMMdd-HHmmss}_{session.Mode.ToLowerInvariant()}";
        var outputDir = customOutputDirectory ?? Path.Combine(DefaultReportsRoot, folderName);
        Directory.CreateDirectory(outputDir);

        var htmlPath = Path.Combine(outputDir, "relatorio-diagnostico.html");
        var mdPath = Path.Combine(outputDir, "relatorio-diagnostico.md");
        var jsonPath = Path.Combine(outputDir, "dados-sessao.json");
        var csvPath = Path.Combine(outputDir, "telemetria.csv");

        File.WriteAllText(htmlPath, BuildHtml(report), Encoding.UTF8);
        File.WriteAllText(mdPath, BuildMarkdown(report), Encoding.UTF8);
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, JsonOptions), Encoding.UTF8);
        File.WriteAllText(csvPath, BuildCsv(session.Samples), Encoding.UTF8);

        return new GeneratedReportFiles(outputDir, htmlPath, mdPath, jsonPath, csvPath);
    }

    public static string BuildMarkdown(DiagnosticReportData report)
    {
        var sb = new StringBuilder();
        var inv = report.Session.Inventory;
        var s = report.Session;

        sb.AppendLine("# GameSentinel — Relatório de Diagnóstico");
        sb.AppendLine();
        sb.AppendLine($"- **Sessão:** `{s.SessionId}` ({s.Mode})");
        sb.AppendLine($"- **Período:** {s.StartedUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} → {s.EndedUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}");
        sb.AppendLine($"- **Gerado em:** {report.GeneratedUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}");
        sb.AppendLine($"- **Amostras:** {s.Samples.Count} | **Eventos Windows:** {s.Events.Count} | **Incidentes:** {s.Incidents.Count}");
        sb.AppendLine();
        sb.AppendLine("## Resumo Executivo");
        sb.AppendLine();
        sb.AppendLine($"> {report.ExecutiveSummary}");
        sb.AppendLine();

        sb.AppendLine("## Hardware e Ambiente Detectados");
        sb.AppendLine();
        sb.AppendLine($"- **CPU:** {inv.CpuName} ({inv.CpuCores}C/{inv.CpuLogicalProcessors}T)");
        sb.AppendLine($"- **RAM:** {inv.RamTotalGB:F1} GB");
        sb.AppendLine($"- **GPU:** {inv.GpuName} (Driver {inv.GpuDriverVersion}, VRAM {inv.GpuVramTotalMB:F0} MB, PCIe Gen{inv.GpuPcieCurrentGen} x{inv.GpuPcieCurrentWidth} / máx Gen{inv.GpuPcieMaxGen} x{inv.GpuPcieMaxWidth})");
        sb.AppendLine($"- **SO:** {inv.OsVersion} | **Plano de Energia:** {inv.PowerPlanName}");
        sb.AppendLine($"- **Privilégio:** {(inv.IsAdmin ? "Administrador" : "Padrão")} | **HWiNFO64 Shared Memory:** {(inv.HwInfoConnected ? "Conectado" : "Desconectado")}");
        sb.AppendLine($"- **LiveKernelReports (30d):** {inv.LiveKernelDumpCount} dump(s)");
        if (!string.IsNullOrWhiteSpace(inv.SmartAccessNote))
            sb.AppendLine($"- **Nota SMART:** {inv.SmartAccessNote}");
        sb.AppendLine();

        sb.AppendLine("### Unidades de Armazenamento");
        sb.AppendLine();
        sb.AppendLine("| Unidade | Rótulo | Tipo | Barramento | Total | Livre | % Livre | Saúde |");
        sb.AppendLine("|---|---|---|---|---:|---:|---:|---|");
        foreach (var d in inv.Drives)
        {
            sb.AppendLine($"| `{d.DriveLetter}` | {d.VolumeLabel} | {d.MediaType} | {d.BusType} | {d.SizeGB:F1} GB | {d.FreeGB:F1} GB | {d.FreePct:F1}% | {d.HealthStatus} |");
        }
        sb.AppendLine();

        sb.AppendLine("### Monitores Ativos");
        sb.AppendLine();
        foreach (var m in inv.Monitors)
        {
            sb.AppendLine($"- **{m.FriendlyName}** (`{m.DeviceName}`) — {m.Width}x{m.Height} @{m.RefreshRateHz:F0} Hz ({m.OutputTechnology}){(m.IsPrimary ? " [Principal]" : "")}");
        }
        sb.AppendLine();

        sb.AppendLine("## Diagnóstico: Por que 2 monitores desligam e o jogo trava/volta?");
        sb.AppendLine();
        AppendHypothesesMarkdown(sb, report.MonitorDropHypotheses);

        sb.AppendLine("## Diagnóstico: Por que ocorrem travamentos em animações/cutscenes?");
        sb.AppendLine();
        AppendHypothesesMarkdown(sb, report.CutsceneStutterHypotheses);

        sb.AppendLine("## Saúde Geral por Categoria (7 Dimensões)");
        sb.AppendLine();
        sb.AppendLine("| Categoria | Status | Risco | Resumo |");
        sb.AppendLine("|---|---|---:|---|");
        foreach (var c in report.CategoryScores)
        {
            sb.AppendLine($"| **{c.Category}** | {c.Status} | {c.RiskScore}/100 | {c.KeyMetricSummary} |");
        }
        sb.AppendLine();

        sb.AppendLine("## Plano de Ação Priorizado");
        sb.AppendLine();
        foreach (var a in report.PrioritizedActions)
        {
            sb.AppendLine($"{a.Priority}. **[{a.Area}] {a.Action}** — {a.Why}");
        }
        sb.AppendLine();

        if (s.Incidents.Count > 0)
        {
            sb.AppendLine("## Incidentes Detectados");
            sb.AppendLine();
            foreach (var inc in s.Incidents.OrderByDescending(i => i.TimestampUtc).Take(30))
            {
                sb.AppendLine($"- **[{inc.Severity}] {inc.TimestampUtc.ToLocalTime():dd/MM HH:mm:ss}** — **{inc.Title}** ({inc.EventCount}x): {inc.Summary}");
                sb.AppendLine($"  - *Gatilho:* `{inc.TriggerDetails}`");
                if (!string.IsNullOrWhiteSpace(inc.DuringSummary))
                    sb.AppendLine($"  - *Durante:* {inc.DuringSummary}");
            }
            sb.AppendLine();
        }

        if (s.Events.Count > 0)
        {
            sb.AppendLine("## Eventos Relevantes do Windows Event Log (Top 40)");
            sb.AppendLine();
            sb.AppendLine("| Data/Hora | Nível | Provedor | ID | Categoria | Mensagem |");
            sb.AppendLine("|---|---|---|---:|---|---|");
            foreach (var ev in s.Events.OrderByDescending(e => e.TimestampUtc).Take(40))
            {
                var safeMsg = ev.Message.Replace("|", "/").Replace("\r", " ").Replace("\n", " ");
                if (safeMsg.Length > 140) safeMsg = safeMsg[..140] + "...";
                sb.AppendLine($"| {ev.TimestampUtc.ToLocalTime():dd/MM HH:mm:ss} | {ev.Level} | `{ev.ProviderName}` | {ev.EventId} | {ev.Category} | {safeMsg} |");
            }
        }

        return sb.ToString();
    }

    private static void AppendHypothesesMarkdown(StringBuilder sb, List<RootCauseHypothesis> hypotheses)
    {
        foreach (var h in hypotheses)
        {
            sb.AppendLine($"### {h.Title} — **{h.ConfidencePct}%** ({h.Severity})");
            sb.AppendLine();
            sb.AppendLine(h.Explanation);
            sb.AppendLine();
            if (h.Evidence.Count > 0)
            {
                sb.AppendLine("**Evidências:**");
                foreach (var e in h.Evidence) sb.AppendLine($"- {e}");
                sb.AppendLine();
            }
            if (h.RecommendedActions.Count > 0)
            {
                sb.AppendLine("**Ações recomendadas:**");
                foreach (var a in h.RecommendedActions) sb.AppendLine($"- {a}");
                sb.AppendLine();
            }
        }
    }

    public static string BuildCsv(IReadOnlyList<TelemetrySample> samples)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("TimestampUtc,ElapsedSec,CpuPct,RamUsedMB,RamUsedPct,CommitPct,PagesPerSec,PageFaultsPerSec,GpuTempC,GpuHotSpotC,GpuPowerW,GpuLimitW,GpuClockMHz,GpuMemClockMHz,VramUsedMB,VramTotalMB,SharedVramMB,GpuUtilPct,Gpu3DPct,VideoDecodePct,PcieGen,PcieWidth,MaxDiskLatMs,MaxDiskActivePct,V12RailV,CpuTempC,ActiveMonitors,ForegroundProc,IsHung,ThrottleReasons");

        foreach (var s in samples)
        {
            var maxDiskLat = s.Disks.Count > 0 ? s.Disks.Max(d => Math.Max(d.AvgReadLatencyMs, d.AvgWriteLatencyMs)) : 0;
            var maxDiskAct = s.Disks.Count > 0 ? s.Disks.Max(d => d.ActiveTimePct) : 0;
            var fgName = (s.ForegroundProcess?.ProcessName ?? "").Replace(",", " ");
            var reasons = string.Join(";", s.Gpu.ActiveThrottleReasons);

            sb.AppendLine(string.Join(",",
                s.TimestampUtc.ToString("O", ci),
                s.ElapsedSeconds.ToString("F2", ci),
                s.CpuTotalPct.ToString("F1", ci),
                s.RamUsedMB.ToString("F1", ci),
                s.RamUsedPct.ToString("F1", ci),
                s.CommitChargePct.ToString("F1", ci),
                s.PagesPerSec.ToString("F1", ci),
                s.PageFaultsPerSec.ToString("F1", ci),
                s.Gpu.TemperatureC?.ToString("F1", ci) ?? "",
                s.Gpu.HotSpotTempC?.ToString("F1", ci) ?? "",
                s.Gpu.PowerDrawW?.ToString("F2", ci) ?? "",
                s.Gpu.PowerLimitW?.ToString("F2", ci) ?? "",
                s.Gpu.GraphicsClockMHz?.ToString(ci) ?? "",
                s.Gpu.MemoryClockMHz?.ToString(ci) ?? "",
                s.Gpu.VramUsedMB?.ToString("F1", ci) ?? "",
                s.Gpu.VramTotalMB?.ToString("F1", ci) ?? "",
                s.Gpu.SharedVramUsedMB?.ToString("F1", ci) ?? "",
                s.Gpu.GpuUtilPct?.ToString("F1", ci) ?? "",
                s.Gpu.Engine3DUtilPct?.ToString("F1", ci) ?? "",
                (s.Gpu.EngineVideoDecodeUtilPct ?? s.Gpu.DecoderUtilPct)?.ToString("F1", ci) ?? "",
                s.Gpu.PcieGenCurrent?.ToString(ci) ?? "",
                s.Gpu.PcieWidthCurrent?.ToString(ci) ?? "",
                maxDiskLat.ToString("F2", ci),
                maxDiskAct.ToString("F1", ci),
                s.PowerRails?.V12RailV?.ToString("F3", ci) ?? "",
                s.PowerRails?.CpuPackageTempC?.ToString("F1", ci) ?? "",
                s.ActiveMonitorCount.ToString(ci),
                fgName,
                (s.ForegroundProcess?.IsHung ?? false) ? "1" : "0",
                reasons));
        }
        return sb.ToString();
    }

    public static string BuildHtml(DiagnosticReportData report)
    {
        var inv = report.Session.Inventory;
        var s = report.Session;
        static string E(string? str) => WebUtility.HtmlEncode(str ?? string.Empty);

        // Downsample series for responsive offline canvas charts (max 600 points)
        var step = Math.Max(1, s.Samples.Count / 600);
        var chartSamples = new List<object>();
        for (int i = 0; i < s.Samples.Count; i += step)
        {
            var x = s.Samples[i];
            chartSamples.Add(new
            {
                t = Math.Round(x.ElapsedSeconds, 1),
                gpuT = x.Gpu.TemperatureC ?? 0,
                gpuP = x.Gpu.PowerDrawW ?? 0,
                vram = x.Gpu.VramUsedMB ?? 0,
                gpu3D = x.Gpu.Engine3DUtilPct ?? x.Gpu.GpuUtilPct ?? 0,
                cpu = x.CpuTotalPct,
                pages = x.PagesPerSec,
                diskLat = x.Disks.Count > 0 ? x.Disks.Max(d => Math.Max(d.AvgReadLatencyMs, d.AvgWriteLatencyMs)) : 0,
                diskAct = x.Disks.Count > 0 ? x.Disks.Max(d => d.ActiveTimePct) : 0
            });
        }
        var markers = s.Incidents
            .Select(inc => new
            {
                t = Math.Round((inc.TimestampUtc - s.StartedUtc).TotalSeconds, 1),
                label = inc.Title,
                sev = inc.Severity.ToString()
            })
            .Where(m => m.t >= 0 && (s.Samples.Count == 0 || m.t <= s.Samples[^1].ElapsedSeconds + 5))
            .ToList();

        var chartJson = JsonSerializer.Serialize(chartSamples);
        var markerJson = JsonSerializer.Serialize(markers);

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"pt-BR\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine($"<title>GameSentinel — Relatório Diagnóstico ({E(s.SessionId)})</title>");
        sb.AppendLine("""
<style>
  :root {
    --bg: #0d1117; --card: #161b22; --border: #30363d; --text: #e6edf3;
    --muted: #8b949e; --accent: #58a6ff; --ok: #3fb950; --warn: #d29922; --crit: #f85149;
  }
  * { box-sizing: border-box; }
  body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; background: var(--bg); color: var(--text); line-height: 1.5; }
  .wrap { max-width: 1220px; margin: 0 auto; padding: 24px; }
  header { display: flex; justify-content: space-between; align-items: flex-start; flex-wrap: wrap; gap: 16px; border-bottom: 1px solid var(--border); padding-bottom: 16px; margin-bottom: 24px; }
  h1 { margin: 0; font-size: 1.8rem; color: #fff; }
  h2 { margin: 28px 0 12px; font-size: 1.25rem; color: #fff; border-left: 4px solid var(--accent); padding-left: 10px; }
  .meta { color: var(--muted); font-size: 0.9rem; }
  .badge { display: inline-block; padding: 2px 10px; border-radius: 999px; font-size: 0.78rem; font-weight: 600; }
  .b-ok { background: rgba(63,185,80,.18); color: var(--ok); border: 1px solid var(--ok); }
  .b-warn { background: rgba(210,153,34,.18); color: var(--warn); border: 1px solid var(--warn); }
  .b-crit { background: rgba(248,81,73,.18); color: var(--crit); border: 1px solid var(--crit); }
  .exec { background: linear-gradient(135deg, #161b22, #1c2433); border: 1px solid var(--accent); border-radius: 12px; padding: 18px 20px; margin-bottom: 20px; }
  .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(260px, 1fr)); gap: 14px; }
  .card { background: var(--card); border: 1px solid var(--border); border-radius: 10px; padding: 16px; }
  .hyp { border-left: 4px solid var(--accent); margin-bottom: 14px; }
  .hyp.crit { border-left-color: var(--crit); }
  .hyp.warn { border-left-color: var(--warn); }
  .hyp.ok { border-left-color: var(--ok); }
  .bar-bg { background: #21262d; border-radius: 6px; height: 8px; overflow: hidden; margin-top: 8px; }
  .bar-fill { height: 100%; border-radius: 6px; }
  table { width: 100%; border-collapse: collapse; font-size: 0.88rem; background: var(--card); border-radius: 10px; overflow: hidden; border: 1px solid var(--border); }
  th, td { text-align: left; padding: 9px 12px; border-bottom: 1px solid var(--border); vertical-align: top; }
  th { background: #1f2631; color: #c9d1d9; font-weight: 600; }
  code { background: #21262d; padding: 1px 6px; border-radius: 4px; font-size: 0.85em; }
  canvas { width: 100%; height: 220px; background: #0f141b; border: 1px solid var(--border); border-radius: 8px; display: block; margin-top: 8px; }
  .chart-legend { font-size: 0.82rem; color: var(--muted); display: flex; gap: 14px; margin-top: 6px; flex-wrap: wrap; }
  .dot { display: inline-block; width: 10px; height: 10px; border-radius: 50%; margin-right: 5px; }
  ul { margin: 6px 0 0; padding-left: 20px; }
</style>
""");
        sb.AppendLine("</head><body><div class=\"wrap\">");

        sb.AppendLine($"<header><div><h1>GameSentinel — Relatório Diagnóstico</h1><div class=\"meta\">Sessão <code>{E(s.SessionId)}</code> • Modo: <strong>{E(s.Mode)}</strong> • {s.StartedUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} → {s.EndedUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}</div></div>");
        sb.AppendLine($"<div class=\"meta\">Amostras: <strong>{s.Samples.Count}</strong> • Eventos: <strong>{s.Events.Count}</strong> • Incidentes: <strong>{s.Incidents.Count}</strong></div></header>");

        sb.AppendLine($"<div class=\"exec\"><strong>Resumo Executivo</strong><p style=\"margin:6px 0 0\">{E(report.ExecutiveSummary)}</p></div>");

        // Hardware summary cards
        sb.AppendLine("<div class=\"grid\">");
        sb.AppendLine($"<div class=\"card\"><strong>GPU & Barramento</strong><div class=\"meta\">{E(inv.GpuName)}<br>Driver {E(inv.GpuDriverVersion)} • VRAM {inv.GpuVramTotalMB:F0} MB<br>PCIe atual: Gen{inv.GpuPcieCurrentGen} x{inv.GpuPcieCurrentWidth} (máx Gen{inv.GpuPcieMaxGen} x{inv.GpuPcieMaxWidth})</div></div>");
        sb.AppendLine($"<div class=\"card\"><strong>CPU & Memória</strong><div class=\"meta\">{E(inv.CpuName)}<br>{inv.CpuCores}C/{inv.CpuLogicalProcessors}T • RAM {inv.RamTotalGB:F1} GB<br>Plano: {E(inv.PowerPlanName)}</div></div>");
        sb.AppendLine($"<div class=\"card\"><strong>Monitores ({inv.Monitors.Count})</strong><div class=\"meta\">{string.Join("<br>", inv.Monitors.Select(m => $"{E(m.FriendlyName)} — {m.Width}x{m.Height} @{m.RefreshRateHz:F0}Hz ({E(m.OutputTechnology)})"))}</div></div>");
        sb.AppendLine($"<div class=\"card\"><strong>Sensores & Privilégios</strong><div class=\"meta\">Admin: {(inv.IsAdmin ? "Sim" : "Não")}<br>HWiNFO64: {(inv.HwInfoConnected ? "Conectado" : "Desconectado")}<br>LiveKernelDumps (30d): {inv.LiveKernelDumpCount}</div></div>");
        sb.AppendLine("</div>");

        // Storage table
        sb.AppendLine("<h2>Armazenamento</h2><table><thead><tr><th>Unidade</th><th>Rótulo</th><th>Tipo</th><th>Total</th><th>Livre</th><th>% Livre</th><th>Saúde</th></tr></thead><tbody>");
        foreach (var d in inv.Drives)
        {
            var badgeCls = d.FreePct < 10 ? "b-crit" : (d.FreePct < 15 ? "b-warn" : "b-ok");
            sb.AppendLine($"<tr><td><code>{E(d.DriveLetter)}</code></td><td>{E(d.VolumeLabel)}</td><td>{E(d.MediaType)} ({E(d.BusType)})</td><td>{d.SizeGB:F1} GB</td><td>{d.FreeGB:F1} GB</td><td><span class=\"badge {badgeCls}\">{d.FreePct:F1}%</span></td><td>{E(d.HealthStatus)}</td></tr>");
        }
        sb.AppendLine("</tbody></table>");

        // Symptom A
        sb.AppendLine("<h2>Por que 2 monitores desligam e o jogo trava/volta?</h2>");
        AppendHypothesesHtml(sb, report.MonitorDropHypotheses);

        // Symptom B
        sb.AppendLine("<h2>Por que ocorrem travamentos no início de animações/cutscenes?</h2>");
        AppendHypothesesHtml(sb, report.CutsceneStutterHypotheses);

        // 7-Dimension health grid
        sb.AppendLine("<h2>Saúde Geral do Sistema (7 Categorias)</h2><div class=\"grid\">");
        foreach (var c in report.CategoryScores)
        {
            var cls = c.Status == "Crítico" ? "b-crit" : (c.Status == "Atenção" ? "b-warn" : "b-ok");
            var col = c.Status == "Crítico" ? "#f85149" : (c.Status == "Atenção" ? "#d29922" : "#3fb950");
            sb.AppendLine($"<div class=\"card\"><div style=\"display:flex;justify-content:space-between;align-items:center\"><strong>{E(c.Category)}</strong><span class=\"badge {cls}\">{E(c.Status)} ({c.RiskScore})</span></div>");
            sb.AppendLine($"<div class=\"bar-bg\"><div class=\"bar-fill\" style=\"width:{c.RiskScore}%;background:{col}\"></div></div>");
            sb.AppendLine($"<div class=\"meta\" style=\"margin-top:8px\">{E(c.KeyMetricSummary)}</div></div>");
        }
        sb.AppendLine("</div>");

        // Interactive Offline Charts
        if (chartSamples.Count > 1)
        {
            sb.AppendLine("<h2>Telemetria ao Vivo (Gráficos Offline)</h2>");
            sb.AppendLine("<div class=\"card\"><strong>GPU — Temperatura (°C), Potência (W) e Uso 3D (%)</strong><canvas id=\"cGpu\"></canvas><div class=\"chart-legend\"><span><i class=\"dot\" style=\"background:#f85149\"></i>Temp °C</span><span><i class=\"dot\" style=\"background:#d29922\"></i>Power W</span><span><i class=\"dot\" style=\"background:#58a6ff\"></i>3D %</span><span><i class=\"dot\" style=\"background:#ff7b72\"></i>Marcador de Incidente</span></div></div>");
            sb.AppendLine("<div class=\"card\" style=\"margin-top:12px\"><strong>CPU (%), Hard Page Faults e Latência Máx. de Disco (ms)</strong><canvas id=\"cSys\"></canvas><div class=\"chart-legend\"><span><i class=\"dot\" style=\"background:#a371f7\"></i>CPU %</span><span><i class=\"dot\" style=\"background:#3fb950\"></i>Disk Lat ms</span><span><i class=\"dot\" style=\"background:#f0883e\"></i>Disk Active %</span></div></div>");
        }

        // Prioritized actions
        if (report.PrioritizedActions.Count > 0)
        {
            sb.AppendLine("<h2>Plano de Ação Priorizado</h2><table><thead><tr><th>#</th><th>Área</th><th>Ação Recomendada</th><th>Motivo</th></tr></thead><tbody>");
            foreach (var a in report.PrioritizedActions)
                sb.AppendLine($"<tr><td>{a.Priority}</td><td><strong>{E(a.Area)}</strong></td><td>{E(a.Action)}</td><td class=\"meta\">{E(a.Why)}</td></tr>");
            sb.AppendLine("</tbody></table>");
        }

        // Incidents table
        if (s.Incidents.Count > 0)
        {
            sb.AppendLine("<h2>Incidentes e Caixa-Preta</h2><table><thead><tr><th>Data/Hora</th><th>Sev.</th><th>Título</th><th>Evidência / Janela</th></tr></thead><tbody>");
            foreach (var inc in s.Incidents.OrderByDescending(i => i.TimestampUtc).Take(50))
            {
                var cls = inc.Severity == IncidentSeverity.Critical ? "b-crit" : (inc.Severity == IncidentSeverity.Warning ? "b-warn" : "b-ok");
                var procs = inc.TopProcesses.Count > 0 ? $"<br><span class=\"meta\">Top procs: {E(string.Join(", ", inc.TopProcesses.Take(5).Select(p => $"{p.ProcessName}({p.CpuPct:F0}%/{p.WorkingSetMB:F0}MB)")))}</span>" : "";
                sb.AppendLine($"<tr><td>{inc.TimestampUtc.ToLocalTime():dd/MM HH:mm:ss}</td><td><span class=\"badge {cls}\">{inc.Severity}</span></td><td><strong>{E(inc.Title)}</strong> ({inc.EventCount}x)<br><span class=\"meta\">{E(inc.TriggerDetails)}</span></td><td>{E(inc.Summary)}<br><span class=\"meta\"><strong>Durante:</strong> {E(inc.DuringSummary)}</span>{procs}</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        // Event log table
        if (s.Events.Count > 0)
        {
            sb.AppendLine("<h2>Eventos Relevantes do Windows Event Log</h2><table><thead><tr><th>Data/Hora</th><th>Nível</th><th>Provedor</th><th>ID</th><th>Categoria</th><th>Mensagem</th></tr></thead><tbody>");
            foreach (var ev in s.Events.OrderByDescending(e => e.TimestampUtc).Take(80))
            {
                var cls = ev.Level is "Critical" or "Error" ? "b-crit" : (ev.Level == "Warning" ? "b-warn" : "b-ok");
                sb.AppendLine($"<tr><td>{ev.TimestampUtc.ToLocalTime():dd/MM HH:mm:ss}</td><td><span class=\"badge {cls}\">{E(ev.Level)}</span></td><td><code>{E(ev.ProviderName)}</code></td><td>{ev.EventId}</td><td>{E(ev.Category)}</td><td class=\"meta\">{E(ev.Message)}</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        if (chartSamples.Count > 1)
        {
            sb.AppendLine("<script>");
            sb.AppendLine($"const DATA = {chartJson};");
            sb.AppendLine($"const MARKERS = {markerJson};");
            sb.AppendLine("""
function drawChart(canvasId, series, yMax) {
  const c = document.getElementById(canvasId);
  if (!c || DATA.length < 2) return;
  const dpr = window.devicePixelRatio || 1;
  const w = c.clientWidth || 900, h = c.clientHeight || 220;
  c.width = w * dpr; c.height = h * dpr;
  const ctx = c.getContext('2d');
  ctx.scale(dpr, dpr);
  const pad = { l: 42, r: 14, t: 14, b: 24 };
  const pw = w - pad.l - pad.r, ph = h - pad.t - pad.b;
  const tMin = DATA[0].t, tMax = Math.max(tMin + 1, DATA[DATA.length - 1].t);
  const xOf = t => pad.l + ((t - tMin) / (tMax - tMin)) * pw;
  const yOf = v => pad.t + ph - (Math.min(yMax, Math.max(0, v)) / yMax) * ph;

  ctx.strokeStyle = '#21262d'; ctx.lineWidth = 1;
  ctx.fillStyle = '#8b949e'; ctx.font = '11px sans-serif';
  for (let i = 0; i <= 4; i++) {
    const val = (yMax / 4) * i;
    const y = yOf(val);
    ctx.beginPath(); ctx.moveTo(pad.l, y); ctx.lineTo(w - pad.r, y); ctx.stroke();
    ctx.fillText(Math.round(val).toString(), 6, y + 4);
  }
  ctx.fillText(tMin.toFixed(0)+'s', pad.l, h - 6);
  ctx.fillText(tMax.toFixed(0)+'s', w - pad.r - 28, h - 6);

  MARKERS.forEach(m => {
    const mx = xOf(m.t);
    ctx.save();
    ctx.strokeStyle = m.sev === 'Critical' ? 'rgba(248,81,73,0.7)' : 'rgba(210,153,34,0.7)';
    ctx.setLineDash([4, 3]);
    ctx.beginPath(); ctx.moveTo(mx, pad.t); ctx.lineTo(mx, pad.t + ph); ctx.stroke();
    ctx.restore();
  });

  series.forEach(s => {
    ctx.strokeStyle = s.color; ctx.lineWidth = 1.8;
    ctx.beginPath();
    DATA.forEach((pt, idx) => {
      const x = xOf(pt.t), y = yOf(pt[s.key] || 0);
      if (idx === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
    });
    ctx.stroke();
  });
}
drawChart('cGpu', [{key:'gpuT',color:'#f85149'},{key:'gpuP',color:'#d29922'},{key:'gpu3D',color:'#58a6ff'}], 200);
drawChart('cSys', [{key:'cpu',color:'#a371f7'},{key:'diskLat',color:'#3fb950'},{key:'diskAct',color:'#f0883e'}], 120);
""");
            sb.AppendLine("</script>");
        }

        sb.AppendLine("</div></body></html>");
        return sb.ToString();
    }

    private static void AppendHypothesesHtml(StringBuilder sb, List<RootCauseHypothesis> hypotheses)
    {
        static string E(string? str) => WebUtility.HtmlEncode(str ?? string.Empty);
        foreach (var h in hypotheses)
        {
            var cls = h.Severity == "Crítico" ? "crit" : (h.Severity == "Atenção" ? "warn" : "ok");
            var bCls = h.Severity == "Crítico" ? "b-crit" : (h.Severity == "Atenção" ? "b-warn" : "b-ok");
            sb.AppendLine($"<div class=\"card hyp {cls}\"><div style=\"display:flex;justify-content:space-between;align-items:center;gap:10px;flex-wrap:wrap\"><strong>{E(h.Title)}</strong><span class=\"badge {bCls}\">{h.ConfidencePct}% • {E(h.Severity)}</span></div>");
            sb.AppendLine($"<p style=\"margin:8px 0;color:#c9d1d9\">{E(h.Explanation)}</p>");
            if (h.Evidence.Count > 0)
            {
                sb.AppendLine("<strong>Evidências:</strong><ul>");
                foreach (var e in h.Evidence) sb.AppendLine($"<li class=\"meta\">{E(e)}</li>");
                sb.AppendLine("</ul>");
            }
            if (h.RecommendedActions.Count > 0)
            {
                sb.AppendLine("<strong style=\"display:block;margin-top:8px\">Ações recomendadas:</strong><ul>");
                foreach (var a in h.RecommendedActions) sb.AppendLine($"<li>{E(a)}</li>");
                sb.AppendLine("</ul>");
            }
            sb.AppendLine("</div>");
        }
    }
}
