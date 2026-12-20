# ADR 0007: vídeo da tela em H.264 pelo Media Foundation

- **Status:** aceito. Substitui a parte de codificação do ADR 0003; a captura continua GDI.
- **Data:** 2026-12-20

## Contexto

Com JPEG, cada quadro é uma foto inteira (cerca de 120 KiB em 1080p). Numa conexão real pela internet medimos 7,8 quadros/s e cerca de 8 Mbps. O README pede H.264 pelo Media Foundation, 1080p a 30 fps e 1–4 Mbps.

## Decisão

1. **Codificador e decodificador do próprio Windows** (Media Foundation), chamados direto por vtables COM, sem pacote NuGet. Os slots e GUIDs foram conferidos nos cabeçalhos do Windows SDK 10.0.26100 (`mftransform.h`, `mfobjects.h`, `codecapi.h`, `mfapi.h`).
   - Encoder: perfil Main, controle de taxa por qualidade (70), modo de baixa latência, NV12 BT.601 de faixa limitada.
   - Decoder: modo de baixa latência; cada unidade sai na hora. Trata a mudança de formato do fluxo e recorta para o tamanho do cabeçalho autenticado.
2. **Rejeitado: Vortice.MediaFoundation.** Depende de `SharpGen.Runtime` 2.4.2-beta; não queremos um pacote beta no caminho que lê dados vindos de outro PC.
3. **Transporte sem mudança de canal.** Os quadros H.264 usam o mesmo canal `screen` e o mesmo `ScreenFrameCodec` (formato `H264 = 2`), com o mesmo limite de tamanho e a mesma direção única.
4. **Negociação pelo subprotocolo do data channel.** Quem acessa cria o canal `screen` com `protocol = "desklume-h264"` quando tem decodificador (`H264Decoder.IsAvailable()`, checado uma vez). O PC acessado só manda H.264 se leu esse valor. Versões antigas não anunciam e continuam recebendo JPEG.
5. **Volta automática para JPEG.** Se o PC acessado não tem codificador (por exemplo, Windows N sem o Media Feature Pack), a captura passa para JPEG até o fim da sessão. Quem anunciou H.264 aceita os dois formatos.
6. **Ritmo:** até 30 quadros/s com H.264 (intervalo de 33 ms) e 8 quadros/s com JPEG. A tela parada não gera quadro.
7. **Resolução:** no máximo 1920 de largura e dimensões pares. Ao mudar a resolução, o codificador é recriado e começa com um quadro-chave.

## Consequências

- Medido em 1280×720: primeiro quadro (chave) de 241 KB e os seguintes perto de 200 bytes quando pouco muda; PSNR de 40,5 dB; cerca de 15 ms por quadro.
- O canal é confiável e ordenado, então não há perda de quadros de referência. Em compensação, um quadro grande atrasa os seguintes. Não há pedido de quadro-chave pelo visualizador; isso só será necessário com um canal não confiável ou RTP.
- Dados corrompidos vindos do outro PC são descartados pelo decoder, sem derrubar o programa (coberto por teste).
- A captura ainda é GDI no monitor principal. DXGI Desktop Duplication continua pendente.
