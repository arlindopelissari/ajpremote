# Relatório da fase 1

Data: 2026-11-29

## Escopo entregue

- Solução .NET 10 com Client e Operator WPF, Core, Protocol, Transport, Capture.Windows e Input.Windows.
- Máquina de estados única: `Requested`, `Accepted`, `Negotiating`, `Connected` e estados terminais.
- Consentimento explícito por sessão e escopo, identidade técnica verificada, duração máxima, revogação e autorização cancelável.
- Contratos C#, OpenAPI 3.1 e JSON Schema para HTTP/WSS.
- Fronteira `IPeerTransport`; LAN offline é criada sem servidores ICE externos.
- Scaffold Cloudflare Worker, Durable Object hibernável, migração D1, autenticação OIDC fail-closed e testes Miniflare.
- CI Windows/Linux, restore locked, testes, auditoria de dependências e publicação ZIP autocontida não assinada.
- ADRs de protocolo e seleção WebRTC, com spike reproduzível.

## Comandos e resultados reais

Executados neste host Windows:

- `dotnet restore AJP.Remote.slnx --locked-mode`: sucesso.
- `dotnet build AJP.Remote.slnx --configuration Release --no-restore`: sucesso, 0 erros e 0 avisos.
- `dotnet test --solution AJP.Remote.slnx --configuration Release --no-build`: 23/23 testes aprovados.
- `dotnet list AJP.Remote.slnx package --vulnerable --include-transitive`: nenhum pacote vulnerável nas fontes consultadas.
- `npm run lint`: sucesso.
- `npm run typecheck`: sucesso.
- `npm test`: 3 arquivos, 12/12 testes aprovados.
- `npm audit --audit-level=high`: 0 vulnerabilidades reportadas.
- Publicação `win-x64 --self-contained true`: sucesso, 405 arquivos, 146.099.928 bytes e nenhum MSI/MSIX.
- Spike SIPSorcery 10.0.17: restore, execução DTLS/SCTP e publish single-file concluídos; artefato do spike com 84.784.145 bytes.

## Limitações e blockers

- `npm run d1:migrate:local` não executou localmente: Node 20.19.0 está abaixo do requisito do Wrangler 4.169.1 (Node >= 22.12). A migração foi aplicada em Miniflare; a CI usa Node 24 e contém o comando Wrangler, mas a execução remota da CI não foi observada.
- O cliente autocontido não foi validado em VM limpa sem .NET, usuário padrão ou Windows 10/11 reais.
- O executável não está assinado e não constitui release.
- O spike WebRTC não aprova uma dependência; consulte o ADR. Não há transporte, vídeo, captura ou input funcional.
- O Worker não foi implantado. O enrollment retorna 501 até prova de posse/token curto serem definidos; OIDC e TURN não funcionam com placeholders.
- Acesso LAN por IP/hostname está priorizado na UI e nos contratos, mas o listener TLS pertence à próxima fase e continua indisponível.
- A revisão de segurança ainda bloqueia a fase 2 conforme `docs/security/phase-1-review.md`.

## Próximo passo permitido

Resolver os bloqueadores de segurança e aprovar o ADR WebRTC. Somente depois, iniciar a fase 2 pela LAN autenticada offline: identidade criptográfica, pareamento por fingerprint, listener opt-in restrito e visualização somente leitura antes de qualquer input.
