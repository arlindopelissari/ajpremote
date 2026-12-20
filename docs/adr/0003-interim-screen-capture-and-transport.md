# ADR 0003: captura e transmissão de tela provisórias (GDI + JPEG por data channel)

- **Status:** aceito como provisório. A codificação foi substituída por H.264 no ADR 0007 (JPEG ficou como volta automática); a captura GDI continua até a troca por DXGI. A classe agora se chama `GdiScreenFrameSource`.
- **Data:** 2026-11-29

## Contexto

O README define três requisitos para a mídia:
- captura por DXGI Desktop Duplication;
- codificação H.264 pelo Media Foundation, com fallback por software validado;
- metas de 1080p a 30 fps e 1–4 Mbps, com latência p95 abaixo de 150 ms na LAN.

Para chegar lá falta muito: interop D3D11/DXGI, o MFT H.264, a empacotação RTP de vídeo no SIPSorcery, a decodificação e a renderização. O ADR 0001 também exclui o `SIPSorceryMedia.FFmpeg`.

Hoje a sessão LAN já autentica, coleta consentimento e conecta por WebRTC, mas ainda não mostra a tela. Para validar o fluxo de ponta a ponta entre dois PCs, precisamos de uma visualização funcional. Ela não pode criar dependências novas nem enfraquecer o controle de consentimento.

## Decisão

1. **Captura (`GdiJpegScreenFrameSource`):**
   - usa GDI `BitBlt` no monitor principal e desenha o cursor no quadro;
   - roda numa thread STA dedicada;
   - não envia quadro quando a imagem não mudou;
   - o cliente declara `PerMonitorV2` no manifesto para trabalhar em pixels físicos e usa `asInvoker`, sem elevação.
2. **Codificação:** JPEG pelo WIC/WPF (`JpegBitmapEncoder`), qualidade 70 e largura máxima de 1920 px. Usa só componentes do Windows/.NET, sem NuGet novo.
3. **Transporte:**
   - terceiro data channel `screen`, ordenado e confiável, criado pelo técnico (offerer);
   - o fluxo é **unidirecional**: só o PC assistido (answerer) envia. Se o técnico tenta enviar, recebe `invalid_direction`; se o cliente recebe dados nesse canal, a sessão cai com `invalid_direction`;
   - o transporte só entra em `Connected` com os três canais abertos.
4. **Protocolo (`ScreenFrameCodec`):**
   - cabeçalho binário de 20 bytes e pedaços de no máximo 16 KiB, o mesmo limite das outras mensagens;
   - quadro de até 8 MiB e dimensões de até 8192 px;
   - a remontagem descarta o quadro inteiro em qualquer inconsistência e nunca entrega um quadro parcial;
   - o técnico também descarta o quadro se as dimensões decodificadas divergirem do cabeçalho.
5. **Autorização:**
   - o envio é feito pelo `ScreenStreamer` dentro da `LanClientSession`;
   - só começa depois de `MarkConnected`, com uma `SessionAuthorization(ViewScreen)` obtida na máquina de estados;
   - `EnsureActive` é verificado antes de cada captura e de cada envio;
   - revogação, expiração, Encerrar ou queda da sessão cancelam a captura na hora;
   - falha de captura encerra a sessão com `capture_failed`.
6. **Controle de fluxo:** se o buffer local do canal passa de 1 MiB, o quadro é pulado em vez de enfileirado. O intervalo mínimo entre capturas é de 125 ms (cerca de 8 fps).

## Consequências

- O fluxo ver a tela com consentimento passa a ser testável entre dois PCs, sem dependência nova.
- **Não atende às metas de desempenho do README.** O JPEG por quadro consome muito mais banda que H.264 (estimativa de 5–20 Mbps na LAN, ainda não medida), e o GDI gasta mais CPU que DXGI.
- Captura só o monitor principal. Secure desktop, UAC e tela bloqueada não são capturados: o quadro é pulado e a imagem congela, o que está fora do MVP conforme o README.
- O canal `screen` é confiável e ordenado, então em perda há retransmissão. Isso é aceitável na LAN, mas não deve ser usado em WAN com TURN.
- O decodificador JPEG do WIC processa dados de um peer autenticado e pinado. Os limites de tamanho e dimensão reduzem, mas não eliminam, o risco de bugs no parser. A revisão de segurança deve registrar isso.

## Plano de substituição

1. Spike de DXGI Desktop Duplication, com validação de dependência (por exemplo, Vortice.Windows, MIT) ou interop próprio.
2. MFT H.264 em hardware, com fallback por software, enviado em track de vídeo WebRTC.
3. Medição em hardware real: resolução, FPS, bitrate, CPU/GPU e latência.
4. Remoção do caminho JPEG, ou manutenção apenas como fallback documentado.

## Evidências

- `tests/Ajp.Remote.Protocol.Tests/ScreenFrameCodecTests.cs`: ida e volta, pedaço faltando, quadro misturado, cabeçalho adulterado e limites.
- `tests/Ajp.Remote.Transport.Tests/ScreenChannelTests.cs`: quadro de 100 KB do cliente ao técnico por WebRTC real; envio pelo técnico rejeitado.
- `tests/Ajp.Remote.Core.Tests/LanScreenStreamingTests.cs`:
  - consentimento só de visualização transmite;
  - recusa nunca captura;
  - revogação para a captura;
  - falha de captura encerra os dois lados.
- `tests/Ajp.Remote.Capture.Windows.Tests`: captura GDI real gera JPEG decodificável. Exige sessão Windows interativa.

## Adendo (2026-12-18): vazão do data channel

- **Problema:** a SIPSorcery 10.0.17 envia no máximo 4 pacotes SCTP a cada 50 ms, com janela inicial de 4.380 bytes que quase não cresce (issue #1088). Em loopback isso limitava quadros de 170 KB a 1,3 por segundo.
- **Contorno:** `SctpSendWindow` ajusta dois campos internos da biblioteca por `UnsafeAccessor`, somente na LAN: remove a pausa fixa e mantém piso de 64 KB na janela. A vazão medida em loopback passou para 13,9 quadros/s. A fila local de quadros caiu de 1 MB para 256 KB, para reduzir o atraso.
- **Riscos:** depende de campos internos da versão fixada, então um teste de vazão detecta a regressão. Não foi medido em Wi-Fi ou com perda de pacotes, situação em que a thread de envio pode consumir CPU enquanto espera a confirmação.
- **Remoção:** quando a tela passar para H.264 em faixa de mídia.
