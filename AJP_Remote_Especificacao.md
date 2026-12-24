# AJP Remote — especificação para implementação

> Nome do produto desde 2026-12-24: **Deskfly** (antes, DeskLume e AJP Remote). "AJP Remote" permanece nos nomes internos e de arquivos do projeto. Plano comercial: `docs/deskfly/plano.md`.

## Objetivo
Aplicativo próprio de suporte remoto corporativo Windows, em português brasileiro, com acesso assistido, cliente portátil e infraestrutura Cloudflare serverless. Não depender de AnyDesk, RustDesk, VPS, SQL Server ou servidor Windows central. O domínio real será informado posteriormente; usar `remote.example.com` como placeholder.

## Requisitos obrigatórios
- LAN: conectar por IPv4, IPv6 ou hostname (ex.: `192.168.0.20`, `PC-FINANCEIRO`), sem internet, DNS público ou Cloudflare. Resolver nomes pelo sistema operacional. Porta TCP configurável, proposta 47950; nunca expor à internet. Listener local opt-in, limitado às interfaces/redes autorizadas e firewall restrito. Sem UPnP ou abertura automática de portas. Informar quando o firewall impedir conexão; não desativá-lo.
- WAN **sem login** (decisão de 2026-12-18, ADR 0005): qualquer PC com o aplicativo pode enviar um pedido a um ID, e só o consentimento local dá acesso. A identidade de cada PC é a chave gerada por ele.
- WAN: conectar pelo ID público do cliente (proposta: 12 dígitos aleatórios, únicos, não sequenciais, com restrição de unicidade no banco). ID é endereço, não credencial. Presença e sinalização por Cloudflare; vídeo e comandos por WebRTC direto, TURN gerenciado quando necessário.
- Cliente portátil: executar sem instalação, sem serviço Windows e sem privilégio administrativo; início com o Windows opcional e desligado por padrão (ADR 0006). Fechar encerra listener, sessão e presença, exceto com o início automático ligado, quando o ícone ao lado do relógio mantém a presença até "Sair". Distribuir ZIP autocontido inicialmente; validar EXE único como objetivo, sem prometer que bibliotecas nativas não precisarão de extração. ID fixo desde a primeira abertura, sempre guardado criptografado no perfil do usuário, sem opção; temporário só se a gravação falhar.
- Aplicativo único (aprovado em 2026-12-18): o mesmo executável portátil acessa e é acessado, com uso semelhante ao do AnyDesk e identidade visual própria. "Cliente" e "técnico" abaixo são papéis na sessão, não programas separados.
- Técnico: campos de IP/hostname ou ID, identificação por chave na WAN e na LAN, visualização e controle separados. Cliente exibe identidade do técnico, pedido de acesso, permissões solicitadas, aceitar/rejeitar e botão de encerramento sempre visível. Sem consentimento, não capturar nem controlar.
- Windows 11 x64 e Windows 10 x64 quando ainda suportado/ESU; testar compatibilidade real. Não implementar serviços persistentes, tela de login, UAC secure desktop, terminal ou gravação no MVP.
- Recursos aprovados em 2026-12-18, em etapas: copiar e colar, depois transferência de arquivos, cada um com permissão própria concedida pelo cliente em cada sessão. Acesso com senha também foi aprovado, mas depende de ADR e revisão de segurança próprias antes da implementação; serviço persistente, tela de login e secure desktop continuam fora.

## Arquitetura
```mermaid
flowchart TD
 T[Técnico Windows] <-->|LAN: sinalização TLS local + WebRTC direto| C[Cliente portátil Windows]
 T <-->|HTTPS / WSS| W[Cloudflare Worker]
 C <-->|HTTPS / WSS| W
 W --> D[Durable Objects: presença e sessão]
 W --> B[D1: dispositivos e auditoria]
 W --> K[Cloudflare Realtime TURN: credenciais temporárias]
 T <-->|WAN: WebRTC P2P DTLS-SRTP / SCTP| C
 T <-.->|Fallback| R[TURN gerenciado]
 R <-.-> C
```
LAN não utiliza W, D, B, K ou R. WAN não exige listener público no cliente. DNS apenas resolve endpoints, não transporta a tela. Em LAN o listener de sinalização é necessário no cliente, mesmo sem servidor central. Usar ICE local sem servidores externos na LAN; não tentar WAN automaticamente se LAN falhar. Não passar vídeo pelos Workers ou Durable Objects. TURN pode retransmitir mídia criptografada e tem custo variável.

## Stack proposta
- C#/.NET 10 LTS, WPF, Windows x64. Caso a toolchain disponível não suporte, documentar e solicitar decisão antes de alterar target. DXGI Desktop Duplication, fallback de captura somente após testes; Media Foundation H.264 com fallback software validado.
- WebRTC: criar interface `IPeerTransport`; spike obrigatório para selecionar biblioteca nativa/C# mantida, com licença compatível, suporte a vídeo, data channel, ICE/TURN e distribuição portable. Não presumir que uma biblioteca resolve encoding/capture; não criar criptografia própria. Fixar versões e registrar ADR. Se não houver alternativa segura, bloquear entrega de controle remoto e informar.
- Cloudflare Workers TypeScript, Durable Objects com SQLite e WebSocket Hibernation, D1 via migrations, Wrangler, painel web estático posterior. Cloudflare Realtime TURN por API de credenciais temporárias; nunca distribuir chave de emissão. Validar planos, limites, custos e endpoints no momento da implementação.

## Organização do repositório
```text
AGENTS.md
README.md
.codex/agents/*.toml
src/Ajp.Remote.Client/
src/Ajp.Remote.Core/
src/Ajp.Remote.Protocol/
src/Ajp.Remote.Capture.Windows/
src/Ajp.Remote.Input.Windows/
src/Ajp.Remote.Transport/
cloudflare/src/
cloudflare/migrations/
cloudflare/test/
tests/
docs/adr/
docs/security/
scripts/
.github/workflows/
```
Separar UI, consentimento, transporte e APIs do Windows. Reusar Core/Protocol; não duplicar máquina de estados. Usar async/await, CancellationToken, filas limitadas, descarte de recursos e logs estruturados sem dados sensíveis.

## Fluxo LAN
1. Cliente inicia modo LAN explicitamente, mostra endereço/porta e identidade criptográfica.
2. Técnico resolve hostname/IP e estabelece sinalização TLS com validação de identidade. Sem PKI corporativa, usar pareamento inicial com impressão digital SHA-256 comparada por canal confiável, antes de aceitar certificado; persistir pin apenas com autorização. Rejeitar mudança de chave até novo pareamento. Técnico também apresenta identidade verificável; cliente confirma pareamento e identidade, não apenas nome autodeclarado.
3. Negociar sessão autenticada, solicitar consentimento local, trocar SDP/ICE e vincular fingerprints DTLS à sinalização autenticada. Após autorização, capturar tela e permitir comandos apenas conforme escopo aprovado.
4. Desconectar imediatamente ao revogar, fechar, perder sessão ou expirar autorização. Registrar metadados em log local; sem sincronização obrigatória.

## Fluxo WAN
1. Cliente inicia sessão temporária/inscreve dispositivo e recebe ID. Identidade de dispositivo por chave gerada localmente; armazenamento DPAPI quando autorizado. Token de curta duração e renovação/revogação; separar identidade de sessão.
2. Não há contas. Cada PC abre um WSS ao Worker e prova a posse da chave do seu ID. Um Durable Object por ID mantém a presença e abre um túnel entre os dois aplicativos, que fazem TLS mútuo por dentro dele. Não permitir enumeração pública de IDs.
3. Cliente vê o ID verificado de quem pede, com aviso de que o nome é declarado, e aceita ou recusa; consentimento por sessão/escopo, com expiração. Negociação SDP/ICE vinculada a sessão e pares autenticados; credenciais TURN temporárias emitidas pelo Worker somente a sessões autorizadas.
4. ICE tenta direto e depois relay; mostrar tipo de conexão e métricas. Data channel confiável para teclas/botões; movimento pode usar canal não ordenado limitado, com descarte de eventos antigos. Nunca aplicar comandos anteriores à autorização.
5. Revogação, perda de autorização ou desconexão encerra captura e input; soltar teclas/botões pressionados. Sessão expira por inatividade e duração máxima configurável. Reconexão deve revalidar autorização; não reativar automaticamente após encerramento explícito.

## Contratos iniciais
HTTPS `/v1/devices`, `/v1/health`; WSS `/v1/device`, `/v1/call`, `/v1/answer` (ADR 0005). Definir OpenAPI e schemas antes de implementar. WSS envelope versionado: `version`, `type`, `sessionId`, `messageId`, `payload`; identidade e tenant derivados da autenticação, nunca confiados ao payload. Tipos: presence, request, accept, reject, offer, answer, ice, revoke, end, heartbeat, error. Limitar tamanho, frequência e validade, rejeitar replay e transições inválidas. Estados: Requested, Accepted, Negotiating, Connected, Ended/Rejected/Expired. Controle remoto exige estado Connected + permissão ativa. Não confiar em relógio cliente para autorização.

D1: somente devices (ID único, chave pública, status, datas). O servidor não guarda sessões, nomes nem endereços IP. Presença efêmera em DO, não atualizar D1 a cada heartbeat. Parametrizar SQL, remover IDs temporários após 2 dias; os fixos nunca são liberados. Nunca armazenar teclas, imagens, SDP completo, tokens ou senhas em logs.

## Segurança e operação
- TLS/WSS, WebRTC DTLS-SRTP e data channel criptografado; autenticar fingerprints/identidades. Não anunciar E2EE resistente a comprometimento do serviço de sinalização sem prova e revisão específica.
- Rate limit por dispositivo e IP; IDs não autorizam acesso; proteger contra brute force, replay, session fixation, CSRF quando aplicável, uso de ID alheio e abuso TURN. Desafios assinados, de uso único e ligados ao papel e aos IDs. Não implementar login improvisado.
- Cliente visível durante sessão, revogação imediata, privilégios mínimos, sem bypass de UAC/UIPI, Defender ou firewall. SendInput tem limites de integridade; mostrar mensagem quando bloqueado. Tela bloqueada/secure desktop fora do MVP.
- Secrets via Wrangler secrets e ambiente de CI, nunca no Git ou executável. Separar dev/staging/prod; deploy produtivo e alteração DNS somente após autorização. Domínio customizado para Worker; endpoint TURN conforme documentação Cloudflare, sem assumir proxy DNS genérico para UDP.
- Assinar executáveis antes de distribuição corporativa; validar hashes e dependências, SBOM, licenças e atualizações assinadas (atualização automática posterior). Sem telemetria invasiva.

## Qualidade e critérios de aceite
Metas iniciais, não garantias: 1080p/30fps adaptativos, 1–4 Mbps em carga típica, latência visual LAN p95 <150 ms e WAN p95 <350 ms em condições controladas. Medir em hardware real, registrar resolução, RTT, FPS, bitrate, CPU/GPU, perdas e modo ICE. Reduzir qualidade com congestionamento. Começar com monitor único e DPI correto; tratar múltiplos monitores depois.
- Dois PCs/VMs Windows na LAN com internet desligada: IP e hostname funcionam, nenhum endpoint externo consultado pelo aplicativo; rejeição impede mídia/input; fechamento interrompe conexão.
- WAN em redes diferentes, NAT e CGNAT; testar UDP direto e fallback TURN (incluindo rede restritiva); medir e registrar falhas sem desativar segurança.
- Cliente portable em VM limpa, usuário padrão, sem .NET instalado previamente; sem serviço, e início com o Windows só se o usuário ligar; documentar extração/arquivos temporários e dependências reais.
- Testes negativos: certificado alterado, desafio repetido, ID inválido ou alheio, controle sem consentimento, revogação, mensagens grandes, perda de conexão, DPI e UAC.
- CI: restore/build/test .NET em Windows, lint/typecheck/test Workers, migrations em banco local, auditoria de dependências. Não afirmar teste executado quando não foi.

## Ordem de execução
1. Scaffold, contratos, ADRs, CI e testes de estado/consentimento. Spike WebRTC/encoding/portable em paralelo sem compartilhar arquivos.
2. LAN autenticada: pareamento, sinalização, tela somente leitura, depois input e revogação.
3. Cloudflare local/staging: D1, DO, WSS, presença/ID e túnel; integrar ao desktop.
4. WAN WebRTC + TURN; testes reais de rede e limites de custo.
5. Empacotamento portable, revisão independente, documentação e release staging. Produção só após aprovação.

## Referências oficiais
- https://developers.cloudflare.com/durable-objects/best-practices/websockets/
- https://developers.cloudflare.com/realtime/turn/
- https://developers.cloudflare.com/d1/
- https://developers.cloudflare.com/workers/
- https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api
- https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput
- https://developers.openai.com/codex/ — verificar formato de agentes conforme versão instalada.
