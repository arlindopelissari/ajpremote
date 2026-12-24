# Progresso da fase 2 — LAN autenticada (parcial)

Data: 2026-11-29

## Escopo entregue

- `Ajp.Remote.Transport/Lan`: identidade local ECDSA P-256 temporária, fingerprint SHA-256 do SubjectPublicKeyInfo, pins por processo (uso único, vida do processo e revogação), resolvedor IPv4/IPv6/hostname pelo sistema operacional restrito a endereços privados, listener TLS 1.2/1.3 mútuo com bind explícito (sem `Any`), limite de conexões e timeout de handshake, conector com validação por fingerprint, handshake de pareamento com nonce e confirmação local nos dois lados, canal de sinalização com framing limitado, vínculo à sessão e rejeição de replay.

## Correções desta iteração

- **Schannel e chave efêmera:** no Windows, `X509KeyStorageFlags.EphemeralKeySet` não é aceito pelo Schannel para autenticação TLS e o listener abortava todo handshake. A identidade passa a usar `UserKeySet` sem `PersistKeySet` no Windows (chave no perfil do usuário apenas até `Dispose`) e mantém `EphemeralKeySet` nas demais plataformas.
- **Mapeamento de falhas:** `IOException` durante o handshake agora vira `LanConnectionException` (`TlsAuthenticationFailed`, ou falha de rede quando a causa é `SocketException`).
- **Listener:** handshake abortado, rejeitado ou expirado descarta apenas aquele peer, sem afetar o loop de aceitação.
- **Testes novos:** técnico sem pin é rejeitado e o handler não é chamado; pin de uso único é consumido, o papel é respeitado e a revogação remove a confiança.

## Comandos e resultados reais (host Windows 11, SDK 10.0.204, Node 20.19.0)

- `dotnet build AJP.Remote.slnx -c Release`: 0 erros e 0 avisos.
- `dotnet test --solution AJP.Remote.slnx -c Release --no-build`: 37/37 aprovados em 3 execuções consecutivas. Antes da correção: 33/35, com 2 falhas de TLS loopback.
- `npm run lint`, `npm run typecheck`: sucesso.
- `npm test`: 12/12 aprovados.
- `npm audit --audit-level=high`: 0 vulnerabilidades.
- `npm run d1:migrate:local`: não executado, pois o Wrangler exige Node >= 22.12 (mesma limitação da fase 1).

## WebRTC LAN (iteração 2)

- SIPSorcery 10.0.17 referenciado apenas por `Ajp.Remote.Transport` (ADR 0001, opção A). Restore travado, auditoria sem vulnerabilidades e sem FFmpeg no grafo.
- `SipSorceryPeerTransport` com host-only LAN, vínculo de fingerprint DTLS à sinalização, encerramento nos dois lados, canais de controle e de ponteiro e filas limitadas (detalhes no ADR 0001).
- `dotnet build` sem erros nem avisos. `dotnet test`: 61/61 aprovados em 3 execuções consecutivas.

## Sessão LAN ponta a ponta (iteração 3)

- `Ajp.Remote.Core/Lan`: `LanClientSession` e `LanOperatorSession` sobre `LanSessionBase`. O fluxo é TLS mútuo com pin, depois pareamento, `request`, consentimento local, `accept`/`reject`, `offer`/`answer`/`ice` e, por fim, WebRTC.
- Garantias no cliente:
  - o WebRTC só é criado depois do aceite local;
  - `MarkConnected` só ocorre depois de o transporte verificar a fingerprint DTLS;
  - o input só é entregue enquanto `CanControl` for verdadeiro, e o restante é descartado e contado;
  - o diálogo de consentimento é cancelado se a sessão terminar e expira em 2 minutos, o que conta como recusa;
  - revogação, botão Encerrar, expiração, perda do transporte e violação de protocolo encerram os dois lados e cancelam a `SessionAuthorization`.
- Garantias no técnico: o escopo concedido precisa ser um subconjunto não vazio do pedido, e o input é recusado sem `ControlInput`.
- `LanSignalingChannel.CreateForIncomingSession`: o cliente se vincula ao ID da primeira mensagem, que precisa ser `request`.
- **Bug de segurança corrigido em `SessionStateMachine`:** a expiração observada por leitura (`Snapshot`, `CanCapture`, `CanControl`, `GetAuthorization`) mudava o estado sem disparar `Changed`. Com isso, a sessão LAN não encerrava a conexão ao expirar o consentimento. Agora todo caminho de expiração notifica exatamente uma vez e antes de qualquer transição seguinte. Há teste de regressão.
- `dotnet build` sem erros nem avisos. `dotnet test`: 72/72 aprovados em 6 execuções consecutivas. Restore `--locked-mode` passa.

## UI ligada à sessão LAN (iteração 4)

- **Cliente:**
  - opt-in explícito antes de iniciar o listener;
  - cadastro da impressão digital do técnico. O pin fica só em memória e é revogado ao parar o modo LAN ou ao fechar o app;
  - bind apenas nos IPs privados das interfaces ativas e em 127.0.0.1, via `LanLocalAddresses`, nunca em `Any`;
  - exibe endereços, porta e impressão digital do PC, com botão de copiar;
  - painel de pedido com nome e organização declarados e impressão digital verificada;
  - o controle de mouse/teclado vem desmarcado por padrão e a duração pode ser 5 min, 30 min ou 1 h;
  - botão "Encerrar acesso agora" habilitado durante toda a sessão;
  - uma sessão por vez;
  - ao fechar, encerra a sessão e avisa o técnico.
- **Técnico:**
  - campos de nome, organização, IP/hostname, porta, impressão digital do cliente e pedido de controle;
  - exibe a própria impressão digital;
  - mensagens de falha em pt-BR por `LanConnectionFailure`, incluindo firewall;
  - botão "Enviar comando de teste", habilitado só se o cliente concedeu controle.
- **Comando de teste:** o cliente apenas conta o comando e não o aplica. Ainda não existe sink de input.
- **`PinnedPeerApproval`:** aprova o pareamento somente para a chave cadastrada.
- **`LanSessionMessages`:** textos de término e de falha sem dados sensíveis.
- **Verificação:**
  - `dotnet build` sem erros nem avisos e `dotnet test` com 76/76 aprovados;
  - publish self-contained em `artifacts/lan-test/`;
  - os dois executáveis abrem e fecham sem erro, mas o fluxo pela UI não foi automatizado.
## Visualização da tela (iteração 5)

- Segue o ADR 0003 (provisório): captura GDI do monitor principal com cursor, JPEG pelo WIC/WPF e canal `screen` unidirecional do cliente para o técnico, com remontagem limitada pelo `ScreenFrameCodec`.
- **Gate de consentimento:**
  - a captura só começa depois de `Connected`, com uma `SessionAuthorization(ViewScreen)`;
  - a autorização é verificada antes de cada captura e de cada envio;
  - revogação, expiração, Encerrar ou queda param a captura na hora;
  - recusa nunca captura;
  - falha de captura encerra a sessão.
- **Cliente:** manifesto `asInvoker` + `PerMonitorV2` e aviso "Sua tela está sendo exibida ao técnico".
- **Técnico:** janela "Tela do cliente" abre ao conectar e mostra resolução, FPS, KiB por quadro e quadros descartados. Fechar a janela encerra a sessão.
- **Testes:** 94/94 aprovados em 3 execuções consecutivas, incluindo os 4 de captura real em sessão interativa. Restore `--locked-mode` passa e não há pacote vulnerável nem dependência NuGet nova.

## Correções do listener e backend (iteração 6, 2026-12-18)

- **Listener LAN:** cada endereço de bind ocupava uma vaga só por esperar conexão. Com mais endereços que vagas, parte deles não respondia, e conexões ociosas sem identidade bloqueavam o técnico. Agora os handshakes pendentes têm limites próprios (32 no total, 4 por IP de origem), as vagas de sessão só contam conexões autenticadas e o excedente é fechado na hora.
- **Desligamento:** parar o listener com handshake pendente não propaga mais o cancelamento como exceção.
- **Worker:** erros das rotas autenticadas agora retornam a resposta estruturada (faltava `await`).
- **`scripts/verify.ps1`:** passa a falhar quando `dotnet` ou `npm` falham e quando há pacote NuGet vulnerável.
- **Dependências de desenvolvimento:** Wrangler 4.176.0 e `@cloudflare/vitest-plugin` 1.13.0. Exigem Node >= 22.19.
- **D1 de staging:** banco `ajp-remote-staging` criado, com a migração 0001 aplicada, e configurado em `env.staging`. O Worker não foi publicado.
- **Risco residual:** muitos IPs de origem diferentes na mesma LAN ainda podem esgotar os 32 handshakes pendentes.

## Aplicativo único, controle e copiar e colar (iteração 7, 2026-12-18)

- **Aplicativo único** (ADR 0004): tela inicial com endereço próprio, campo de conexão e contatos; janela de pedido sempre no topo; visualizador com controle e tela cheia.
- **Mouse e teclado:** `RemoteInputCodec` e `SendInputSink`, com escopo verificado em cada comando e liberação de teclas e botões ao encerrar.
- **Perfil opcional:** identidade e contatos criptografados com DPAPI, apenas se o usuário marcar a opção. Desmarcar apaga o arquivo.
- **Copiar e colar:** texto, com permissão própria.
- **Desempenho:** vazão da tela corrigida (adendo do ADR 0003).
- **Portátil:** `scripts/publish-portable.ps1` gera `artifacts/portable/DeskLume.exe` (78 MB, não assinado).
- **Verificação:** 119/119 testes em 3 execuções. O fluxo pela interface foi automatizado no executável portátil, em conta sem elevação, com duas instâncias no mesmo PC: recusar, aceitar, visualizar a ~7,7 quadros/s, encerrar, salvar e apagar o perfil.

## Conexão por ID pela internet (iteração 8, 2026-12-18)

- **Servidor (ADR 0005):** registro de ID, presença por Durable Object e túnel. Saiu o modelo de login (OIDC, tenants e sessões), que nunca foi publicado.
- **Aplicativo:** mostra o ID, conecta por ID, guarda a chave de cada ID e bloqueia se ela mudar. A internet pode ser desligada nas configurações.
- **Build:** o endereço do servidor é definido em `publish-portable.ps1 -Server`. Sem ele, o aplicativo usa só a rede local.
- **Verificação:** testes do Worker no runtime local; testes .NET contra o `wrangler dev` (`AJP_TEST_RELAY`); interface automatizada com dois aplicativos portáteis no mesmo PC, sem nenhuma porta em escuta.
- **Produção (2026-12-18, autorizada pelo responsável):** Worker `ajp-remote-api` em `https://remote.ajptech.com.br`, banco `ajp-remote-production` (migrações 0001 e 0002). `workers.dev` e URLs de prévia desligados. O banco de staging continua com a migração 0001 e sem Worker.
- **Build de produção:** `./scripts/publish-portable.ps1 -Server https://remote.ajptech.com.br`.
- **Verificação em produção:** 124/124 testes em 3 execuções com `AJP_TEST_RELAY` e interface automatizada, com os dois aplicativos no mesmo PC.
- **Download público:** `https://remote.ajptech.com.br/ajpremote.exe`, sem login. O arquivo é dividido em partes por causa do limite de 25 MiB por asset (`cloudflare/src/download.ts`). Tamanho e SHA-256 do arquivo baixado conferidos com o original.
- **Atualizar o programa publicado:** `publish-portable.ps1 -Server https://remote.ajptech.com.br`, depois `prepare-download.ps1` e, em `cloudflare/`, `npm run deploy:production`.
- **Plano gratuito:** 100 mil requisições por dia; ao exceder, o serviço falha até a renovação diária.

## ID fixo e início com o Windows (iteração 9, 2026-12-19)

- ID mantido desde a primeira abertura, "Iniciar com o Windows" opcional, ícone ao lado do relógio e uma só cópia por usuário (ADR 0006).
- **Verificação:** interface automatizada no executável portátil contra produção: mesmo ID ao reabrir e ao executar o comando de inicialização; pedido recebido com a janela escondida; desligar. O PC não foi reiniciado de verdade.

## Nome DeskLume (iteração 10, 2026-12-19)

- Textos, executável, pasta de dados e início com o Windows usam o nome novo. O ID e os contatos da pasta antiga são copiados, e versões antigas e novas se conectam.
- O servidor aceita `/desklume.exe` e o endereço antigo. **Publicado em 2026-12-20** (versão 427bfdd0, SHA-256 47103985…5618), com a AJP Tech como desenvolvedora nas propriedades do arquivo e nas configurações.

## Mouse e teclado (iteração 11, 2026-12-20)

- Decisão do responsável pelo produto: no pedido de acesso, "Controlar meu mouse e teclado" já vem marcado. A pessoa ainda precisa clicar em Aceitar e pode desmarcar antes.
- Durante o acesso, "Permitir controlar meu mouse e teclado" bloqueia e libera os comandos na hora, sem encerrar a sessão. Só pode reduzir o que foi aceito. Ao bloquear, teclas e botões pressionados são soltos.
- Testado pela interface com dois DeskLume no mesmo PC: caixa marcada ao abrir, opção visível durante o acesso, marcar e desmarcar sem derrubar a sessão. **Não testado:** se um comando real é ignorado enquanto bloqueado. Quem acessa não recebe aviso do bloqueio.
- Publicado em 2026-12-20 (versão d2368273, SHA-256 dd39e62f…5ee2). **Essa versão tinha um defeito:** a caixa nova, já marcada, disparava um evento antes de a janela existir por completo. A janela de pedido falhava, e o pedido ficava esperando para sempre. Corrigido no mesmo dia (a janela só reage depois de montada; e, se a janela de pedido falhar, o pedido é recusado na hora). Republicado como a210a9ef (SHA-256 fae1c5da…f8b), com as Configurações novas.

## Configurações (iteração 11b, 2026-12-20)

- Tela de Configurações com seções: Geral, Conexão, Acesso a este PC (som no pedido, encerrar por inatividade, bloquear o PC ao terminar), Exibição (ajustar, tamanho original, esticar; abrir em tela cheia) e Sobre.
- Testado pela interface: gravar, reabrir e manter os valores. **Não testado:** som audível e bloqueio do PC de verdade.

## Vídeo H.264 (iteração 12, 2026-12-20)

- ADR 0007. Quem acessa anuncia H.264 pelo subprotocolo do canal `screen`; o PC acessado manda H.264 até 30 quadros/s, ou JPEG se não tiver codificador.
- Testes: escolha do formato com e sem anúncio, volta para JPEG, captura real em H.264 decodificada de novo, codificador e decodificador (qualidade, 1080p, dados corrompidos). Total: 137 de 137.
- Pela interface, dois DeskLume no mesmo PC ligados pelo ID (servidor de produção): H.264 em 1920×1080, de 25 a 28 quadros/s, cerca de 1 Mbps. No mesmo cenário, o JPEG fazia 2,3 quadros/s.
- Encerrar por inatividade testado de ponta a ponta (5 minutos). O visualizador deixou de enviar movimentos do mouse repetidos, que o Windows gera quando a imagem muda debaixo do cursor parado e que impediam a contagem.
- Quando um lado encerra, o outro às vezes vê a conexão cair antes de receber o motivo. O PC acessado encerra na hora, de propósito. A mensagem agora diz "o outro lado encerrou ou a rede caiu".
- Numa das quatro rodadas completas, um teste de transporte falhou; nas outras três, e em cinco rodadas só do transporte, tudo passou. Não foi possível identificar qual teste falhou.
- Publicado em 2026-12-20 (versão d92bb964, SHA-256 9fe44471…3d72).

## Versão no rodapé (0.13.0, 2026-12-20)

- A janela principal mostra a versão e o código curto do commit no rodapé, por exemplo "versão 0.13.0 (1a2b3c4)". O número fica em `Directory.Build.props`.
- Teste real entre redes diferentes (PC 849286590488): pedido aceito e janela aberta em 7 s, mas a **primeira imagem levou 56 s**. Depois, de 2 a 8 imagens/s em JPEG 1920×1200, cerca de 200 KiB cada. O outro PC mandou JPEG, provavelmente por estar com versão anterior. Causa da demora inicial ainda não investigada.

## Executável menor e limpeza (0.14.0, 2026-12-20)

- Teste real com 0.13.0 nos dois lados, em redes diferentes (PC 849286590488): H.264 1920×1200, de 26 a 29 imagens/s, cerca de 1,8 Mbps, primeira imagem em cerca de 6 s. Os 56 s do teste anterior vinham da versão antiga do outro PC.
- Teto de taxa (CBR 3 Mbps) **testado e recusado**: na rolagem rápida de uma página de texto em 1080p, o codificador do Windows ficou em 26 Mbps com nitidez de 13 dB (ilegível) e demorou segundos para voltar. O modo de qualidade deu 33 Mbps com 43 dB. Continua o modo de qualidade; numa rede fraca, o limite de fila (256 KiB) pula quadros em vez de acumular atraso.
- Executável de 78,4 MB para 65,3 MB: só as traduções pt-BR do .NET (eram 13 idiomas) e o ícone perto do relógio feito com Shell_NotifyIcon direto (`TrayIcon.cs`), sem Windows Forms. Testado: o ícone aparece e o clique reabre a janela. **Não testado:** menu do botão direito e o aviso ao esconder.
- Removidos `src/Ajp.Remote.Operator` (fora da solução desde o ADR 0004) e o `package.json` da raiz (cópia do wrangler; o projeto usa a de `cloudflare/`).

## Página da conta com compra (2026-12-21)

- Visual novo da página `/conta`, nas cores do aplicativo, com tela de entrar e criar conta, situação da assinatura, dias restantes e download.
- Compra e renovação pelo Mercado Pago (Checkout Pro, API de Orders), com o preço decidido e a confirmação feita só pelo servidor (ADR 0009). Migração `0005_purchases.sql`.
- Revisão de segurança independente: falhas corrigidas e testadas (ADR 0009).
- Mudança para um plano maior paga só a diferença (ADR 0009, decisão 5).
- Testes do servidor: 54 de 54, com o Mercado Pago simulado. **Não testado:** compra no Mercado Pago de teste real e o envio real de e-mail.

## Licença no aplicativo e plano Free (2026-12-21)

- **Conta no aplicativo:** nova seção "Conta e plano" nas Configurações, com login, situação do plano, "Atualizar", "Sair desta conta" e a lista de PCs com "Desconectar" quando não há vaga. O rodapé mostra o plano.
- **Licença assinada pelo servidor** e conferida com a chave pública embutida. Cada pedido é assinado pela chave do PC, e o limite de vagas é aplicado no banco (ADR 0010). Migração `0006_app_license_and_free.sql`.
- **Conferência da licença:** ao abrir, a cada 15 minutos e antes de cada conexão, sem bloquear a conexão quando o servidor falha.
- **Pausas do Free:** a cada 5 minutos de sessão, um anúncio desenhado pelo próprio aplicativo cobre a tela e os comandos param. "Encerrar" continua ativo. O servidor guarda a contagem das pausas.
- **Página `/conta`:** mostra os PCs em uso.
- **Revisão de segurança independente:** as falhas foram corrigidas e testadas (ADR 0010).
- **Testes:** servidor 67 de 67, .NET 152 (3 ignorados) e ponta a ponta com o servidor local e até 4 cópias do aplicativo (ADR 0010).

## Painel administrativo (2026-12-22)

- **Endereço `/admin`,** no mesmo Worker, sempre pela API. Para entrar: senha da conta e código de um app autenticador. A 2ª etapa é configurada por um endereço enviado ao e-mail (ADR 0011). Migração `0007_admin_panel.sql`.
- **Seções:** visão geral, clientes (assinatura de cortesia, cancelar, liberar vaga, desativar conta), preços, regra do Free, anúncios e registro.
- **Registro de tudo** em `admin_audit`, gravado na mesma transação da mudança. O banco impede alterar ou apagar esse registro.
- **Revisão de segurança independente:** nenhuma falha grave; os pontos apontados foram corrigidos e testados (ADR 0011).
- **Testes:** servidor 77 de 77. **Ainda não publicado:** a migração 0007 não foi aplicada em produção e não há administrador criado.

## Novo nome: Deskfly (0.16.0, 2026-12-24)

- O programa passa a se chamar **Deskfly**: janelas, arquivo `Deskfly.exe`, página da conta, painel, e-mails e download `/deskfly.exe` (ADR 0012).
- O ID, a conta e o início com o Windows são levados do DeskLume para o Deskfly. Os textos internos das assinaturas não mudam, então a versão 0.15.0 continua funcionando.
- Testes: servidor 77 de 77; .NET 152 (3 ignorados); cópia do ID conferida com o aplicativo compilado.

## Limitações

- Após reiniciar, o PC só fica acessível depois que o usuário entra no Windows, e alguém precisa aceitar o pedido.
- A conexão por ID só foi testada dentro de um PC. Faltam redes diferentes, NAT e CGNAT.
- Não há retransmissor (TURN): quando a conexão direta falhar, a sessão não abre.
- O H.264 ainda não foi medido entre dois PCs diferentes.
- Mouse, teclado e área de transferência reais não foram testados entre dois PCs. Os testes usam simulações desses recursos.
- O executável não foi testado em uma conta de usuário padrão de outro PC nem em VM limpa.
- A liberação de entrada no firewall exige um administrador (ADR 0004).
- Não há heartbeat nem timeout de inatividade na sinalização LAN.
- Nome e organização são autodeclarados, embora vinculados à chave fixada.
- A captura é GDI e pega apenas o monitor principal.

## Próximo passo

1. Testar entre dois PCs em redes diferentes com a build de produção.
2. Transferência de arquivos, com permissão própria.
3. ADR e revisão de segurança do acesso com senha.
4. Heartbeat e expiração por inatividade.
5. Captura DXGI no lugar da GDI, e escolha do monitor.
