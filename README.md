# GameSentinel

Monitor desktop nativo para Windows 10/11 (`.NET 8 / WPF`) desenvolvido para diagnosticar, com baixíssimo impacto durante jogos, a causa raiz de:

1. **Monitores desligando temporariamente + travamento do jogo com recuperação automática** (ex.: resets de driver `nvlddmkm` / TDR, quedas de link DisplayPort/HDMI/USB-C, energia, PCIe ou saturação de VRAM).
2. **Travamentos pontuais no início de animações e cutscenes** (ex.: SSD quase cheio/alta latência de disco, hard page faults, estouro de VRAM com spill pelo barramento PCIe, pico de decodificação de vídeo ou processos em segundo plano).

Ao final de cada sessão — ou via **Análise Histórica (últimos 30 dias)** — o GameSentinel gera um relatório completo e **100% offline**:

- `relatorio-diagnostico.html` — Painel interativo dark mode com gráficos em `<canvas>`, marcadores verticais de incidentes, diagnóstico separado por sintoma e checklist de ações recomendadas.
- `relatorio-diagnostico.md` — Resumo diagnóstico em Markdown.
- `dados-sessao.json` e `telemetria.csv` — Dados estruturados para inspeção externa.

## Arquitetura

- **`src/GameSentinel.Core`** — Coletores nativos e persistência em SQLite (`WAL`):
  - **NVML (`nvml.dll`)**: leitura direta sem spawnar `nvidia-smi` (temperatura, potência W/limite, clocks, VRAM, utilização GPU/Memória/VideoDecode/Encoder, PCIe Gen/Width/TX/RX, fan e bitmask de throttling).
  - **PDH (`pdh.dll` com `PdhAddEnglishCounterW`)**: imune ao idioma do Windows (ex.: `pt-BR`). Coleta CPU, RAM, Pagefile, `Pages/sec`, latência/fila/throughput por disco físico, `GPU Engine` (3D / VideoDecode / Copy) e `GPU Process Memory` (VRAM dedicada vs. compartilhada).
  - **Topologia de Monitores (`QueryDisplayConfig`)**: detecta exatamente quais monitores desligaram/reconectaram e mudanças de resolução/Hz.
  - **Windows Event Log (`EventLogWatcher`)**: captura em tempo real eventos de `nvlddmkm`, `Display` (TDR 4101), `DxgKrnl`, `WHEA-Logger`, `Kernel-Power`, `disk`/`stornvme`/`ntfs`, `Application Error/Hang`, `WER` (`LiveKernelEvent`) e `DWM`.
  - **HWiNFO64 Shared Memory (`Global\HWiNFO_SENS_SM2`)**: integração opcional e segura para anti-cheat (sem driver de kernel) para capturar temperatura da CPU, VRM, GPU Hot Spot e linhas `+12V/+5V/+3.3V` da fonte.
  - **Foreground Game Monitor & Caixa-Preta**: detecta janelas travadas (`SendMessageTimeoutW`), captura top processos durante incidentes e mantém buffer circular pré/pós-evento (30 s antes / 15 s depois).
- **`src/GameSentinel.Analysis`** — Detector de incidentes com debounce, motor determinístico de correlação de causa raiz (7 categorias), scanner histórico dos últimos 30 dias e gerador de relatórios.
- **`src/GameSentinel.App`** — Interface WPF Dark Mode com ícone na bandeja do sistema e atalho global **`Ctrl+Shift+M`** para marcar travamentos durante jogos em tela cheia.
- **`tests/GameSentinel.Tests`** — Suite de testes unitários xUnit.

## Requisitos

- Windows 10/11 (64-bit)
- .NET 8 SDK / Desktop Runtime
- GPU NVIDIA com driver instalado (para leitura NVML; demais sensores funcionam em qualquer PC)
- *(Opcional)* **HWiNFO64** em modo *Sensors-only* com *Shared Memory Support* ativado para sensores de CPU, VRM e linhas da fonte (`+12V/+5V/+3.3V`).

## Como executar

```powershell
# Compilar e testar
dotnet build GameSentinel.sln -c Release
dotnet test GameSentinel.sln -c Release

# Abrir o aplicativo desktop
dotnet run --project src/GameSentinel.App -c Release
```

### Modos via linha de comando (CLI)

```powershell
# Gerar relatório histórico imediato dos últimos 30 dias
.\src\GameSentinel.App\bin\Release\net8.0-windows\GameSentinel.App.exe --historical-report

# Executar coleta rápida de verificação (ex.: 5 segundos) e gerar relatório
.\src\GameSentinel.App\bin\Release\net8.0-windows\GameSentinel.App.exe --smoke-test 5
```

## Como usar durante os jogos

1. Abra o **GameSentinel**. *(Opcional: clique em **Reiniciar como Admin** para liberar saúde SMART/temperatura de SSDs e leitura de `C:\Windows\LiveKernelReports`.)*
2. *(Opcional)* Se quiser monitorar temperatura da CPU e tensão `+12V` da fonte, abra o **HWiNFO64** → **Sensors-only** → **Settings** → marque **Shared Memory Support**.
3. Clique em **Iniciar Monitoramento** e depois em **Minimizar p/ Bandeja**.
4. Jogue normalmente. Se os monitores apagarem ou ocorrer um travamento de cutscene, o detector automático já captura o evento — e você também pode pressionar **`Ctrl+Shift+M`** para gravar uma marcação manual com a caixa-preta (30 s antes + 15 s depois).
5. Ao terminar, clique em **Parar e Gerar Relatório**. O relatório HTML será aberto automaticamente.

Os arquivos gerados ficam em `%LocalAppData%\GameSentinel\Sessions\` (`.db`) e `%LocalAppData%\GameSentinel\Reports\`.

## Segurança e Compatibilidade com Anti-Cheat

O GameSentinel **não instala drivers de kernel** e **não injeta DLLs nos jogos**. Todas as leituras usam APIs oficiais do Windows, NVML e (opcionalmente) a memória compartilhada somente-leitura do HWiNFO64.
