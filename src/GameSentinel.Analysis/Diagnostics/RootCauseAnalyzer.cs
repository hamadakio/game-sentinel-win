using GameSentinel.Core.Models;

namespace GameSentinel.Analysis.Diagnostics;

public record RootCauseHypothesis(
    string Category,
    string Title,
    int ConfidencePct,
    string Severity,
    string Explanation,
    List<string> Evidence,
    List<string> RecommendedActions);

public record CategoryHealthScore(
    string Category,
    int RiskScore,
    string Status,
    string KeyMetricSummary,
    List<string> Findings);

public record PrioritizedAction(
    int Priority,
    string Area,
    string Action,
    string Why);

public record DiagnosticReportData(
    MonitoringSessionSummary Session,
    DateTime GeneratedUtc,
    string ExecutiveSummary,
    List<RootCauseHypothesis> MonitorDropHypotheses,
    List<RootCauseHypothesis> CutsceneStutterHypotheses,
    List<CategoryHealthScore> CategoryScores,
    List<PrioritizedAction> PrioritizedActions,
    List<string> TelemetryHighlights);

public sealed class RootCauseAnalyzer
{
    public DiagnosticReportData Analyze(MonitoringSessionSummary session)
    {
        var inv = session.Inventory;
        var samples = session.Samples;
        var events = session.Events;
        var incidents = session.Incidents;

        // Core metrics aggregation
        var nvmlErrors = events.Where(e =>
            e.ProviderName.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase) ||
            (e.ProviderName.Equals("Display", StringComparison.OrdinalIgnoreCase) && e.EventId == 4101) ||
            e.ProviderName.Contains("DxgKrnl", StringComparison.OrdinalIgnoreCase)).ToList();

        var nvlddmkm153 = nvmlErrors.Count(e => e.ProviderName.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase) && e.EventId == 153);
        var nvlddmkm14 = nvmlErrors.Count(e => e.ProviderName.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase) && e.EventId == 14);
        var tdr4101 = nvmlErrors.Count(e => e.ProviderName.Equals("Display", StringComparison.OrdinalIgnoreCase) && e.EventId == 4101);
        var kernelPower41 = events.Count(e => e.ProviderName.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase) && e.EventId == 41);
        var wheaErrors = events.Where(e => e.ProviderName.Contains("WHEA", StringComparison.OrdinalIgnoreCase)).ToList();
        var diskEvents = events.Where(e => e.Category.Equals("Armazenamento", StringComparison.OrdinalIgnoreCase)).ToList();
        var appHangs = events.Where(e => e.ProviderName.Equals("Application Hang", StringComparison.OrdinalIgnoreCase)).ToList();
        var werGpu = events.Where(e => e.ProviderName.Equals("Windows Error Reporting", StringComparison.OrdinalIgnoreCase)).ToList();

        var monitorDropIncidents = incidents.Where(i => i.Type == IncidentType.MonitorDisconnect).ToList();
        var stutterIncidents = incidents.Where(i => i.Type == IncidentType.GameFreezeOrStutter).ToList();
        var manualMarkers = incidents.Where(i => i.Type == IncidentType.ManualMarker).ToList();

        double maxGpuTemp = samples.Where(s => s.Gpu.TemperatureC.HasValue).Select(s => s.Gpu.TemperatureC!.Value).DefaultIfEmpty(0).Max();
        double maxHotSpot = samples.Where(s => s.Gpu.HotSpotTempC.HasValue).Select(s => s.Gpu.HotSpotTempC!.Value).DefaultIfEmpty(0).Max();
        double maxCpuTemp = samples.Where(s => s.PowerRails?.CpuPackageTempC != null).Select(s => s.PowerRails!.CpuPackageTempC!.Value).DefaultIfEmpty(0).Max();
        double maxGpuPower = samples.Where(s => s.Gpu.PowerDrawW.HasValue).Select(s => s.Gpu.PowerDrawW!.Value).DefaultIfEmpty(0).Max();
        double powerLimit = samples.Where(s => s.Gpu.PowerLimitW.HasValue).Select(s => s.Gpu.PowerLimitW!.Value).DefaultIfEmpty(0).Max();
        double maxVramUsed = samples.Where(s => s.Gpu.VramUsedMB.HasValue).Select(s => s.Gpu.VramUsedMB!.Value).DefaultIfEmpty(0).Max();
        double vramTotal = samples.Where(s => s.Gpu.VramTotalMB.HasValue).Select(s => s.Gpu.VramTotalMB!.Value).DefaultIfEmpty(inv.GpuVramTotalMB).Max();
        double maxVramPct = vramTotal > 0 ? (maxVramUsed / vramTotal) * 100.0 : 0;
        double maxSharedVram = samples.Where(s => s.Gpu.SharedVramUsedMB.HasValue).Select(s => s.Gpu.SharedVramUsedMB!.Value).DefaultIfEmpty(0).Max();
        double maxRamPct = samples.Select(s => s.RamUsedPct).DefaultIfEmpty(0).Max();
        double maxPagesPerSec = samples.Select(s => s.PagesPerSec).DefaultIfEmpty(0).Max();
        double maxDiskLatency = samples.SelectMany(s => s.Disks).Select(d => Math.Max(d.AvgReadLatencyMs, d.AvgWriteLatencyMs)).DefaultIfEmpty(0).Max();
        double maxDiskQueue = samples.SelectMany(s => s.Disks).Select(d => d.QueueLength).DefaultIfEmpty(0).Max();
        double minV12 = samples.Where(s => s.PowerRails?.V12RailV != null).Select(s => s.PowerRails!.V12RailV!.Value).DefaultIfEmpty(0).Min();
        bool hasPowerBrake = samples.Any(s => s.Gpu.ActiveThrottleReasons.Contains("HwPowerBrakeSlowdown"));
        bool hasThermalThrottle = samples.Any(s => s.Gpu.ActiveThrottleReasons.Any(r => r.Contains("Thermal", StringComparison.OrdinalIgnoreCase)));
        bool hasHwSlowdown = samples.Any(s => s.Gpu.ActiveThrottleReasons.Contains("HwSlowdown"));

        var criticalDrives = inv.Drives.Where(d => d.FreePct < 10).ToList();
        var lowSsdDrives = inv.Drives.Where(d => d.FreePct < 15 && (d.MediaType.Contains("SSD", StringComparison.OrdinalIgnoreCase) || d.BusType.Contains("NVMe", StringComparison.OrdinalIgnoreCase) || d.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase))).ToList();
        bool isPcieReduced = inv.GpuPcieMaxWidth > 0 && inv.GpuPcieCurrentWidth > 0 &&
                             (inv.GpuPcieCurrentWidth < inv.GpuPcieMaxWidth || inv.GpuPcieCurrentGen < inv.GpuPcieMaxGen);
        bool hasMixedRefresh = inv.Monitors.Where(m => m.RefreshRateHz > 0).Select(m => Math.Round(m.RefreshRateHz / 10.0)).Distinct().Count() > 1;
        bool hasPortableOrVirtual = inv.Monitors.Any(m => m.FriendlyName.Contains("ARZOPA", StringComparison.OrdinalIgnoreCase) || m.OutputTechnology.Contains("Virtual", StringComparison.OrdinalIgnoreCase));

        // ─────────────────────────────────────────────────────────────────────
        // 1. Symptom A: 2 of 3 monitors turning off + game freezing & recovering
        // ─────────────────────────────────────────────────────────────────────
        var monitorHypotheses = new List<RootCauseHypothesis>();

        if (nvmlErrors.Count > 0 || monitorDropIncidents.Count > 0 || werGpu.Count > 0)
        {
            int conf = 55;
            var evList = new List<string>();
            if (nvlddmkm153 > 0) { conf += 22; evList.Add($"{nvlddmkm153} evento(s) nvlddmkm ID 153 (timeout/reset de driver NVIDIA)."); }
            if (nvlddmkm14 > 0) { conf += 16; evList.Add($"{nvlddmkm14} evento(s) nvlddmkm ID 14 (falha de comando/estado na GPU)."); }
            if (tdr4101 > 0) { conf += 18; evList.Add($"{tdr4101} evento(s) Display ID 4101 (driver de vídeo parou de responder e se recuperou)."); }
            if (monitorDropIncidents.Count > 0) { conf += 12; evList.Add($"{monitorDropIncidents.Count} queda(s) de monitor capturada(s) em tempo real."); }
            if (werGpu.Count > 0) { conf += 8; evList.Add($"{werGpu.Count} relatório(s) WER/LiveKernelEvent relacionados a vídeo."); }
            if (inv.LiveKernelDumpCount > 0) { conf += 8; evList.Add($"{inv.LiveKernelDumpCount} dump(s) encontrado(s) em LiveKernelReports."); }

            monitorHypotheses.Add(new RootCauseHypothesis(
                Category: "GPU / Driver / TDR",
                Title: "Crash e recuperação automática do driver NVIDIA (TDR / nvlddmkm)",
                ConfidencePct: Math.Min(98, conf),
                Severity: "Crítico",
                Explanation: "Quando o driver NVIDIA falha ou excede o tempo limite (TDR), o Windows reinicia o subsistema de vídeo. Isso faz 1 ou 2 monitores perderem sinal por alguns segundos, trava o jogo momentaneamente e em seguida restaura a imagem.",
                Evidence: evList,
                RecommendedActions:
                [
                    "Atualize ou faça instalação limpa do driver NVIDIA usando DDU (Display Driver Uninstaller) em Modo de Segurança.",
                    "Se começou após atualização recente do driver, teste a versão WHQL/Studio anterior.",
                    "Desative temporariamente overclock/undervolt de GPU e MSI Afterburner durante o teste.",
                    "Teste desativar 'Agendamento de GPU acelerado por hardware' (HAGS) nas Configurações Gráficas do Windows."
                ]));
        }

        if (kernelPower41 > 0 || hasPowerBrake || (minV12 > 0 && minV12 < 11.4))
        {
            int conf = 35;
            var evList = new List<string>();
            if (kernelPower41 > 0) { conf += 22; evList.Add($"{kernelPower41} evento(s) Kernel-Power ID 41 (desligamento/travamento abrupto)."); }
            if (hasPowerBrake) { conf += 30; evList.Add("GPU acionou flag HwPowerBrakeSlowdown (queda/limitação de energia PCIe/fonte)."); }
            if (minV12 > 0 && minV12 < 11.4) { conf += 30; evList.Add($"Linha +12V caiu para {minV12:F3} V (abaixo do mínimo ATX de 11,40 V)."); }

            monitorHypotheses.Add(new RootCauseHypothesis(
                Category: "Energia / Fonte / Power",
                Title: "Instabilidade elétrica / pico transitório de energia da GPU ou fonte",
                ConfidencePct: Math.Min(95, conf),
                Severity: conf >= 65 ? "Crítico" : "Atenção",
                Explanation: "Picos rápidos de consumo da GPU somados a vários monitores ou quedas na linha +12V podem provocar reset da placa de vídeo ou desligamento abrupto do PC.",
                Evidence: evList,
                RecommendedActions:
                [
                    "Verifique se o cabo de alimentação PCIe está bem encaixado até o clique (sem adaptadores frouxos ou daisy-chain).",
                    "Deixe o HWiNFO64 aberto com 'Shared Memory Support' ativo durante o jogo para registrar a mínima da linha +12V.",
                    "Se o PC estiver em filtro de linha/estabilizador sobrecarregado, teste diretamente em tomada aterrada."
                ]));
        }

        if (inv.Monitors.Count >= 2 && (hasMixedRefresh || hasPortableOrVirtual))
        {
            int conf = 42;
            var evList = new List<string>
            {
                $"Setup com {inv.Monitors.Count} monitores ativos: {string.Join(", ", inv.Monitors.Select(m => $"{m.FriendlyName} ({m.Width}x{m.Height} @{m.RefreshRateHz:F0}Hz {m.OutputTechnology})"))}"
            };
            if (hasMixedRefresh)
            {
                conf += 14;
                evList.Add("Taxas de atualização diferentes detectadas entre monitores (pode acionar re-sincronização DWM/DisplayPort).");
            }
            if (hasPortableOrVirtual)
            {
                conf += 10;
                evList.Add("Monitor portátil/USB-C ou driver de monitor virtual detectado no sistema.");
            }

            monitorHypotheses.Add(new RootCauseHypothesis(
                Category: "Barramento PCIe / Monitores",
                Title: "Instabilidade de link multi-monitor (cabo, energia do monitor portátil ou driver virtual)",
                ConfidencePct: Math.Min(82, conf),
                Severity: "Atenção",
                Explanation: "Monitores com taxas de atualização mistas, cabos DisplayPort/HDMI de qualidade limítrofe ou alimentação insuficiente em monitores portáteis podem derrubar 2 telas ao alternar modo de vídeo ou em picos de largura de banda.",
                Evidence: evList,
                RecommendedActions:
                [
                    "Teste jogar em 'Tela Cheia em Janela' (Borderless) e observe se os apagões param.",
                    "Se usar monitor portátil (ex.: ARZOPA), alimente-o com carregador externo próprio em vez de depender apenas da USB do PC.",
                    "Teste cabos DisplayPort/HDMI certificados e desative temporariamente G-Sync/FreeSync nos monitores secundários.",
                    "Teste desconectar 1 monitor temporariamente ou desabilitar o Meta Virtual Monitor quando não estiver usando VR."
                ]));
        }

        if (maxGpuTemp >= 83 || maxHotSpot >= 95 || hasThermalThrottle)
        {
            int conf = hasThermalThrottle ? 85 : 58;
            var evList = new List<string>();
            if (maxGpuTemp > 0) evList.Add($"Temperatura máxima da GPU: {maxGpuTemp:F1}°C.");
            if (maxHotSpot > 0) evList.Add($"Hot Spot máximo da GPU: {maxHotSpot:F1}°C.");
            if (hasThermalThrottle) evList.Add("Flag de thermal throttling registrada via NVML.");

            monitorHypotheses.Add(new RootCauseHypothesis(
                Category: "Temperatura / Thermal",
                Title: "Superaquecimento / thermal throttling da GPU",
                ConfidencePct: Math.Min(92, conf),
                Severity: "Crítico",
                Explanation: "Temperaturas elevadas reduzem clocks abruptamente e podem gerar instabilidade no controlador de vídeo e travamentos em jogos.",
                Evidence: evList,
                RecommendedActions:
                [
                    "Limpe filtros/poeira do gabinete e da GPU e verifique se todas as ventoinhas giram normalmente.",
                    "Ajuste a curva de fan da GPU para fluxo mais agressivo acima de 70°C."
                ]));
        }

        if (monitorHypotheses.Count == 0)
        {
            monitorHypotheses.Add(new RootCauseHypothesis(
                Category: "GPU / Driver / TDR",
                Title: "Sem evidência crítica capturada nesta sessão",
                ConfidencePct: 20,
                Severity: "OK",
                Explanation: "Não foram registradas quedas de monitor nem eventos nvlddmkm/TDR durante esta coleta. Mantenha o GameSentinel rodando até o problema acontecer e pressione Ctrl+Shift+M no instante da falha.",
                Evidence: ["Nenhum evento nvlddmkm, Display 4101 ou queda de monitor registrado nesta janela."],
                RecommendedActions: ["Execute uma sessão ao vivo enquanto joga até reproduzir o apagão."]));
        }

        // ─────────────────────────────────────────────────────────────────────
        // 2. Symptom B: Cutscene / Animation Stutters
        // ─────────────────────────────────────────────────────────────────────
        var stutterHypotheses = new List<RootCauseHypothesis>();

        if (criticalDrives.Count > 0 || lowSsdDrives.Count > 0 || maxDiskLatency > 50 || diskEvents.Count > 0)
        {
            int conf = 35;
            var evList = new List<string>();
            if (criticalDrives.Count > 0)
            {
                conf += 35;
                evList.Add($"Unidade(s) em espaço crítico (<10% livre): {string.Join(", ", criticalDrives.Select(d => $"{d.DriveLetter} ({d.FreeGB:F1} GB / {d.FreePct:F1}% livre)"))}.");
            }
            else if (lowSsdDrives.Count > 0)
            {
                conf += 18;
                evList.Add($"SSD(s) com pouco espaço livre (<15%): {string.Join(", ", lowSsdDrives.Select(d => $"{d.DriveLetter} ({d.FreePct:F1}% livre)"))}.");
            }
            if (maxDiskLatency > 50)
            {
                conf += 24;
                evList.Add($"Pico de latência de disco detectado: {maxDiskLatency:F1} ms (fila máx: {maxDiskQueue:F2}).");
            }
            if (diskEvents.Count > 0)
            {
                conf += 20;
                evList.Add($"{diskEvents.Count} evento(s) de erro/alerta de disco ou controladora no Event Log.");
            }

            stutterHypotheses.Add(new RootCauseHypothesis(
                Category: "Armazenamento / Espaço / Disco",
                Title: "SSD quase cheio / colapso de cache SLC e alta latência de leitura/escrita",
                ConfidencePct: Math.Min(96, conf),
                Severity: criticalDrives.Count > 0 || maxDiskLatency > 100 || diskEvents.Count > 0 ? "Crítico" : "Atenção",
                Explanation: "Em SSDs NVMe (especialmente modelos sem DRAM como Kingston NV2), manter menos de 10–15% de espaço livre derruba drasticamente a velocidade e aumenta a latência. No início de cutscenes, o jogo carrega vídeos, texturas, shaders e grava no pagefile simultaneamente — causando congelamento temporário.",
                Evidence: evList,
                RecommendedActions:
                [
                    "Libere espaço imediatamente no disco C: para manter pelo menos 15% a 20% livres (~75–100 GB em um SSD de 500 GB).",
                    "Mova jogos grandes, caches de shader ou arquivos pesados para outro disco (evite rodar jogos modernos no HDD SATA se houver SSD livre).",
                    "Execute o GameSentinel como Administrador para verificar saúde SMART, temperatura e desgaste dos SSDs."
                ]));
        }

        if (maxVramPct >= 88 || maxSharedVram > 1024 || (vramTotal > 0 && vramTotal <= 8400))
        {
            int conf = 35;
            var evList = new List<string>();
            if (vramTotal > 0 && vramTotal <= 8400)
            {
                conf += 15;
                evList.Add($"GPU possui ~{vramTotal / 1024.0:F1} GB de VRAM dedicada — jogos modernos em alta qualidade frequentemente saturam 8 GB em cutscenes.");
            }
            if (maxVramPct >= 88)
            {
                conf += 28;
                evList.Add($"Uso máximo de VRAM atingiu {maxVramPct:F0}% ({maxVramUsed:F0}/{vramTotal:F0} MB).");
            }
            if (maxSharedVram > 1024)
            {
                conf += 24;
                evList.Add($"Uso de memória de vídeo compartilhada (RAM do sistema via PCIe) atingiu {maxSharedVram:F0} MB.");
            }
            if (isPcieReduced)
            {
                conf += 14;
                evList.Add($"Link PCIe operando em Gen{inv.GpuPcieCurrentGen} x{inv.GpuPcieCurrentWidth} (máx. suportado pela GPU: Gen{inv.GpuPcieMaxGen} x{inv.GpuPcieMaxWidth}), reduzindo banda caso haja spill de VRAM.");
            }

            stutterHypotheses.Add(new RootCauseHypothesis(
                Category: "Memória RAM / VRAM",
                Title: "Saturação de VRAM (spillover para RAM via barramento PCIe)",
                ConfidencePct: Math.Min(95, conf),
                Severity: maxVramPct >= 92 || maxSharedVram > 1500 ? "Crítico" : "Atenção",
                Explanation: "Quando uma cutscene carrega assets de alta resolução e a VRAM enche, o driver transfere texturas e buffers pela RAM do sistema através do PCIe. Em placas de 8 GB operando em PCIe 3.0 x8, essa transferência provoca travamento visível de 0,5 s a vários segundos.",
                Evidence: evList,
                RecommendedActions:
                [
                    "Reduza 'Qualidade de Texturas', 'Ray Tracing' ou 'Frame Generation' em jogos que se aproximam de 7,5–8 GB de VRAM.",
                    "Feche abas pesadas do navegador, Discord HW accel ou overlays que consomem VRAM em segundo plano.",
                    "Verifique na BIOS se o slot PCIe principal está configurado corretamente e se Resizable BAR está ativado."
                ]));
        }

        if (maxPagesPerSec > 300 || maxRamPct >= 85 || appHangs.Count > 0 || stutterIncidents.Count > 0)
        {
            int conf = 30;
            var evList = new List<string>();
            if (maxPagesPerSec > 300) { conf += 30; evList.Add($"Pico de Hard Page Faults (Pages/sec): {maxPagesPerSec:F0}/s."); }
            if (maxRamPct >= 85) { conf += 22; evList.Add($"Uso máximo de RAM: {maxRamPct:F0}%."); }
            if (appHangs.Count > 0) { conf += 20; evList.Add($"{appHangs.Count} evento(s) Application Hang no histórico."); }
            if (stutterIncidents.Count > 0) { conf += 15; evList.Add($"{stutterIncidents.Count} stutter(s)/travamento(s) detectado(s) na sessão."); }

            stutterHypotheses.Add(new RootCauseHypothesis(
                Category: "Processos / Software",
                Title: "Paginação pesada (page faults), compilação de shaders ou trava de thread principal",
                ConfidencePct: Math.Min(90, conf),
                Severity: maxPagesPerSec > 1000 || appHangs.Count > 0 ? "Crítico" : "Atenção",
                Explanation: "No início de animações/cutscenes, trocas rápidas de pipeline (decodificador de vídeo + compilação de shader + leitura de arquivo compactado) podem bloquear brevemente a thread principal do jogo.",
                Evidence: evList,
                RecommendedActions:
                [
                    "Aumente o tamanho do Shader Cache no Painel de Controle NVIDIA (ex.: 10 GB ou Ilimitado — após liberar espaço no SSD C:!).",
                    "Verifique o plano de energia (atual: " + inv.PowerPlanName + ") — teste 'Alto Desempenho' durante os jogos para evitar downclock agressivo de CPU."
                ]));
        }

        if (stutterHypotheses.Count == 0)
        {
            stutterHypotheses.Add(new RootCauseHypothesis(
                Category: "Armazenamento / Espaço / Disco",
                Title: "Sem evidência crítica de stutter na janela analisada",
                ConfidencePct: 20,
                Severity: "OK",
                Explanation: "Não houve pico conclusivo de latência de disco, page faults ou estouro de VRAM nesta amostra.",
                Evidence: ["Mantenha o GameSentinel aberto durante jogos com cutscenes e pressione Ctrl+Shift+M quando travar."],
                RecommendedActions: ["Realize uma sessão ao vivo durante uma cutscene problemática."]));
        }

        // ─────────────────────────────────────────────────────────────────────
        // 3. 7-Dimension Category Health Scores
        // ─────────────────────────────────────────────────────────────────────
        var categories = new List<CategoryHealthScore>
        {
            BuildCategory("GPU / Driver / TDR",
                Math.Min(100, nvlddmkm153 * 25 + nvlddmkm14 * 20 + tdr4101 * 25 + werGpu.Count * 15 + inv.LiveKernelDumpCount * 15 + (nvmlErrors.Count > 0 ? 20 : 0)),
                $"nvlddmkm: {nvmlErrors.Count} | WER/LKD: {werGpu.Count + inv.LiveKernelDumpCount}",
                nvmlErrors.Count > 0
                    ? [$"{nvlddmkm153}x nvlddmkm 153, {nvlddmkm14}x nvlddmkm 14, {tdr4101}x Display 4101."]
                    : ["Nenhum erro crítico de driver de vídeo registrado na janela."]),

            BuildCategory("Energia / Fonte / Power",
                Math.Min(100, kernelPower41 * 40 + (hasPowerBrake ? 55 : 0) + (minV12 is > 0 and < 11.4 ? 50 : 0)),
                $"KP41: {kernelPower41} | GPU máx: {(maxGpuPower > 0 ? $"{maxGpuPower:F0}W/{powerLimit:F0}W" : "N/A")} | +12V mín: {(minV12 > 0 ? $"{minV12:F3}V" : "HWiNFO off")}",
                kernelPower41 > 0 || hasPowerBrake || (minV12 is > 0 and < 11.4)
                    ? [$"Kernel-Power 41: {kernelPower41} | HwPowerBrake: {hasPowerBrake} | +12V mín: {(minV12 > 0 ? $"{minV12:F3}V" : "N/A")}."]
                    : ["Nenhuma anomalia elétrica crítica capturada. Abra o HWiNFO64 com Shared Memory para monitorar +12V ao vivo."]),

            BuildCategory("Temperatura / Thermal",
                Math.Min(100, (hasThermalThrottle ? 75 : 0) + (maxGpuTemp >= 88 ? 60 : maxGpuTemp >= 83 ? 35 : 0) + (maxCpuTemp >= 95 ? 55 : maxCpuTemp >= 90 ? 30 : 0)),
                $"GPU máx: {(maxGpuTemp > 0 ? $"{maxGpuTemp:F0}°C" : "N/A")} | HotSpot: {(maxHotSpot > 0 ? $"{maxHotSpot:F0}°C" : "N/A")} | CPU: {(maxCpuTemp > 0 ? $"{maxCpuTemp:F0}°C" : "HWiNFO off")}",
                hasThermalThrottle || maxGpuTemp >= 83 || maxCpuTemp >= 90
                    ? ["Temperatura próxima ou acima do limite de segurança detectada."]
                    : ["Sem evidência de superaquecimento ou thermal throttling na janela analisada."]),

            BuildCategory("Armazenamento / Espaço / Disco",
                Math.Min(100, criticalDrives.Count * 45 + (criticalDrives.Count == 0 && lowSsdDrives.Count > 0 ? 25 : 0) + (maxDiskLatency > 100 ? 40 : maxDiskLatency > 50 ? 25 : 0) + diskEvents.Count * 20),
                $"Drives <10%: {criticalDrives.Count} | Lat máx: {maxDiskLatency:F1} ms | Erros Log: {diskEvents.Count}",
                criticalDrives.Count > 0
                    ? criticalDrives.Select(d => $"{d.DriveLetter} ({d.MediaType} {d.BusType}): apenas {d.FreeGB:F1} GB livres ({d.FreePct:F1}%).").ToList()
                    : ["Espaço livre e latência dentro da faixa aceitável na janela."]),

            BuildCategory("Memória RAM / VRAM",
                Math.Min(100, (maxVramPct >= 95 ? 55 : maxVramPct >= 88 ? 30 : 0) + (maxSharedVram > 1500 ? 40 : maxSharedVram > 1024 ? 20 : 0) + (maxRamPct >= 90 ? 30 : 0) + (maxPagesPerSec > 1000 ? 35 : maxPagesPerSec > 500 ? 20 : 0) + (vramTotal is > 0 and <= 8400 ? 15 : 0)),
                $"VRAM máx: {maxVramUsed:F0}/{vramTotal:F0} MB | RAM máx: {maxRamPct:F0}% | Pages/s: {maxPagesPerSec:F0}",
                vramTotal is > 0 and <= 8400
                    ? [$"GPU com {vramTotal / 1024.0:F1} GB de VRAM; monitorar spill para memória compartilhada (máx {maxSharedVram:F0} MB)."]
                    : ["Sem saturação crítica de RAM/VRAM registrada."]),

            BuildCategory("Barramento PCIe / Monitores",
                Math.Min(100, wheaErrors.Count * 40 + monitorDropIncidents.Count * 35 + (isPcieReduced ? 25 : 0) + (hasMixedRefresh ? 15 : 0) + (hasPortableOrVirtual ? 10 : 0)),
                $"PCIe: Gen{inv.GpuPcieCurrentGen} x{inv.GpuPcieCurrentWidth} (máx x{inv.GpuPcieMaxWidth}) | Monitores: {inv.Monitors.Count} | WHEA: {wheaErrors.Count}",
                BuildPcieMonitorFindings(inv, isPcieReduced, hasMixedRefresh, hasPortableOrVirtual, wheaErrors.Count, monitorDropIncidents.Count)),

            BuildCategory("Processos / Software",
                Math.Min(100, appHangs.Count * 25 + stutterIncidents.Count * 15 + manualMarkers.Count * 10 + (inv.PowerPlanName.Contains("Equilibrado", StringComparison.OrdinalIgnoreCase) || inv.PowerPlanName.Contains("Balanced", StringComparison.OrdinalIgnoreCase) ? 10 : 0)),
                $"Hangs: {appHangs.Count} | Stutters: {stutterIncidents.Count} | Marcações: {manualMarkers.Count} | Plano: {inv.PowerPlanName}",
                [
                    $"Plano de energia ativo: {inv.PowerPlanName}.",
                    appHangs.Count > 0 ? $"{appHangs.Count} travamento(s) de aplicativo registrado(s)." : "Nenhum Application Hang registrado na janela."
                ])
        };

        // ─────────────────────────────────────────────────────────────────────
        // 4. Prioritized Action Checklist
        // ─────────────────────────────────────────────────────────────────────
        var actions = new List<PrioritizedAction>();
        int prio = 1;

        if (criticalDrives.Count > 0)
        {
            var d = criticalDrives[0];
            actions.Add(new PrioritizedAction(prio++, "Armazenamento",
                $"Liberar espaço no drive {d.DriveLetter} (deixar ≥15–20% livres)",
                $"Atualmente apenas {d.FreeGB:F1} GB ({d.FreePct:F1}%) livres. SSD quase cheio degrada fortemente cache SLC, pagefile e carregamento de cutscenes/shaders."));
        }
        if (nvmlErrors.Count > 0 || monitorDropIncidents.Count > 0)
        {
            actions.Add(new PrioritizedAction(prio++, "GPU / Driver",
                "Instalação limpa do driver NVIDIA via DDU em Modo de Segurança",
                $"Foram detectados {nvmlErrors.Count} erro(s) gráficos (nvlddmkm/Display). Isso explica diretamente os monitores apagando e o jogo travando e voltando."));
        }
        if (kernelPower41 > 0 || hasPowerBrake || (minV12 is > 0 and < 11.4))
        {
            actions.Add(new PrioritizedAction(prio++, "Energia / Fonte",
                "Inspecionar cabo PCIe da GPU e monitorar linha +12V com HWiNFO64",
                $"Há sinais de evento de energia (Kernel-Power 41: {kernelPower41}, PowerBrake: {hasPowerBrake})."));
        }
        if (inv.Monitors.Count >= 2)
        {
            actions.Add(new PrioritizedAction(prio++, "Monitores",
                "Testar modo Janela sem Bordas, energia externa no monitor portátil e cabos DP/HDMI",
                $"Setup multi-monitor ({inv.Monitors.Count} telas) pode perder sincronia quando há taxas de atualização mistas ou driver virtual ativo."));
        }
        if (isPcieReduced)
        {
            actions.Add(new PrioritizedAction(prio++, "PCIe / BIOS",
                $"Confirmar banda PCIe da GPU (atual Gen{inv.GpuPcieCurrentGen} x{inv.GpuPcieCurrentWidth} vs máx Gen{inv.GpuPcieMaxGen} x{inv.GpuPcieMaxWidth})",
                "Se a VRAM (8 GB) encher durante cutscenes, a largura de banda PCIe impacta diretamente a severidade do travamento."));
        }
        if (!inv.HwInfoConnected)
        {
            actions.Add(new PrioritizedAction(prio++, "Telemetria",
                "Ativar 'Shared Memory Support' no HWiNFO64 durante a próxima sessão de jogo",
                "Permite capturar temperatura da CPU, GPU Hot Spot, VRM e tensão real +12V/+5V/+3.3V da fonte sem riscos com anti-cheat."));
        }

        // Highlights & Executive Summary
        var highlights = new List<string>
        {
            $"GPU: {inv.GpuName} (Driver {inv.GpuDriverVersion}) — VRAM {inv.GpuVramTotalMB:F0} MB | Link PCIe Gen{inv.GpuPcieCurrentGen} x{inv.GpuPcieCurrentWidth}.",
            $"Monitores ativos ({inv.Monitors.Count}): {string.Join(", ", inv.Monitors.Select(m => $"{m.FriendlyName} ({m.Width}x{m.Height} @{m.RefreshRateHz:F0}Hz)"))}.",
            $"Total de amostras: {samples.Count} | Eventos Windows: {events.Count} | Incidentes: {incidents.Count}."
        };
        if (hasHwSlowdown) highlights.Add("Flag NVML HwSlowdown foi observada durante a sessão.");

        var topMonitor = monitorHypotheses.OrderByDescending(h => h.ConfidencePct).First();
        var topStutter = stutterHypotheses.OrderByDescending(h => h.ConfidencePct).First();
        var execSummary =
            $"Principal suspeita para apagões de monitores: {topMonitor.Title} ({topMonitor.ConfidencePct}% de confiança). " +
            $"Principal suspeita para travamentos em cutscenes: {topStutter.Title} ({topStutter.ConfidencePct}% de confiança).";

        return new DiagnosticReportData(
            Session: session,
            GeneratedUtc: DateTime.UtcNow,
            ExecutiveSummary: execSummary,
            MonitorDropHypotheses: monitorHypotheses.OrderByDescending(h => h.ConfidencePct).ToList(),
            CutsceneStutterHypotheses: stutterHypotheses.OrderByDescending(h => h.ConfidencePct).ToList(),
            CategoryScores: categories,
            PrioritizedActions: actions,
            TelemetryHighlights: highlights);
    }

    private static CategoryHealthScore BuildCategory(string name, int risk, string summary, List<string> findings)
    {
        var status = risk >= 55 ? "Crítico" : (risk >= 25 ? "Atenção" : "OK");
        return new CategoryHealthScore(name, Math.Clamp(risk, 0, 100), status, summary, findings);
    }

    private static List<string> BuildPcieMonitorFindings(
        SystemInventorySnapshot inv, bool isPcieReduced, bool hasMixedRefresh, bool hasPortableOrVirtual, int wheaCount, int monitorDrops)
    {
        var list = new List<string>();
        if (wheaCount > 0) list.Add($"{wheaCount} erro(s) WHEA-Logger (possível erro PCIe/CPU/RAM).");
        if (monitorDrops > 0) list.Add($"{monitorDrops} queda(s) de monitor registrada(s).");
        if (isPcieReduced) list.Add($"GPU em PCIe Gen{inv.GpuPcieCurrentGen} x{inv.GpuPcieCurrentWidth} (máx. Gen{inv.GpuPcieMaxGen} x{inv.GpuPcieMaxWidth}).");
        if (hasMixedRefresh) list.Add("Monitores com taxas de atualização diferentes.");
        if (hasPortableOrVirtual) list.Add("Monitor portátil ou driver virtual detectado.");
        if (list.Count == 0) list.Add("Sem anomalias relevantes de PCIe/monitores.");
        return list;
    }
}
