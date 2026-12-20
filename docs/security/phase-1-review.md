# Revisão de segurança — fase 1

Data: 2026-11-29

## Resultado

A fase 1 permanece **não aprovada para avançar à implementação LAN/WAN**. A revisão independente não encontrou segredos reais, acesso oculto nem bypass de TLS, UAC, firewall ou antivírus. Os controles de consentimento e sinalização receberam correções durante a integração, mas os itens WAN abaixo continuam deliberadamente bloqueados até decisões técnicas e validações posteriores.

## Achados corrigidos na integração

- Consentimento agora emite `SessionAuthorization` não forjável, com `CancellationToken` cancelado em revogação, expiração ou encerramento.
- Expiração de consentimento usa timer e publica a transição `Expired`; captura e input exigem a autorização na assinatura de suas interfaces.
- Payloads WSS são validados estritamente por tipo, inclusive escopo, SDP, fingerprint DTLS, ICE e campos desconhecidos.
- Durable Object recebe o prazo validado, agenda alarm, verifica expiração por mensagem e fecha sockets expirados.
- Replay no Durable Object usa uma janela limitada de 256 identificadores, evitando crescimento ilimitado por mensagem.
- Autorização WAN cruza claims OIDC com tenant, usuário e papéis ativos no D1.
- Credenciais TURN não são emitidas quando restam menos de 60 segundos de sessão.
- IDs de sessão e mensagem usam validação UUID estrita.
- Expiração preguiçosa do consentimento (por leitura de estado) agora dispara `Changed`. Antes, a sessão não era encerrada ao expirar (fase 2, iteração 3).
- O escopo concedido pelo dispositivo é comparado ao escopo originalmente persistido para impedir elevação de visualização para controle.

## Bloqueadores mantidos

1. **Enrollment WAN e prova de posse:** o registro de dispositivo retorna `501 device_enrollment_not_implemented`. Falta definir challenge, prova de posse da chave, armazenamento DPAPI e emissão/renovação/revogação de token curto.
2. **Provedor OIDC/RBAC:** issuer, audience, JWKS, MFA e política corporativa ainda não foram escolhidos. Placeholders falham fechados.
3. **Consistência DO/D1 e auditoria:** as transições do Durable Object ainda não são persistidas transacionalmente no D1 e `audit_events` ainda não recebe eventos. TURN permanece negado enquanto o estado autorizado não estiver comprovado no D1.
4. **Rate limiting:** limites por conta, dispositivo e IP ainda não foram implementados.
5. **WebRTC:** SIPSorcery 10.0.17 aceito pela opção A (Brasil, EULA, sem FFmpeg), conforme o ADR 0001. Continua bloqueado para release até os gates de vídeo, interoperabilidade, LAN offline, TURN, VM limpa e revisão DTLS.
6. **LAN autenticada:** em andamento (ver `docs/phase-2-progress.md`). TLS mútuo com pin de fingerprint, pareamento e listener com bind explícito estão implementados e testados em loopback. Faltam integração na UI, persistência DPAPI de pins, documentação de firewall e teste em dois PCs/VMs offline.

## Riscos residuais médios

- **Decodificação de JPEG remoto (ADR 0003):** o técnico decodifica pelo WIC JPEG vindo de um peer autenticado e pinado. Mitigações:
  - limite de 16 KiB por pedaço, 8 MiB por quadro e 8192 px por dimensão;
  - remontagem fail-closed;
  - conferência das dimensões decodificadas.

  O risco de bug no parser do sistema permanece. A captura no cliente é condicionada à `SessionAuthorization(ViewScreen)`, com teste de revogação.

- GitHub Actions usa tags de ações, ainda não hashes imutáveis.
- Não há sincronização de expiração/encerramento do Durable Object para D1.
- A matriz de testes de rede, DPI, UAC e dois PCs/VMs ainda é manual e pendente.

Nenhum deploy, DNS, credencial, recurso pago ou infraestrutura real foi criado.
