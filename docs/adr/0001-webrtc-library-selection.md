# ADR 0001 — biblioteca WebRTC para Windows

- Status: SIPSorcery 10.0.17 aceito com condições de licença (opção A); release bloqueado até os gates 2–7
- Data: 2026-11-29
- Escopo: fases 1–2, spike de transporte; nenhuma dependência adicionada ao produto

## Contexto

O AJP Remote precisa de vídeo e data channels interoperáveis, ICE direto na LAN
sem consulta externa, ICE/TURN na WAN e distribuição Windows x64 autocontida. A
biblioteca não substitui captura DXGI nem prova encoding H.264. O transporte do
produto deve permanecer atrás de `IPeerTransport`, no projeto Transport.

## Alternativas verificadas

| Alternativa | Manutenção | Vídeo/data/ICE/TURN | Distribuição e licença | Resultado |
|---|---|---|---|---|
| SIPSorcery 10.0.17 | Release estável publicada em 2026-10-02; pacote com alvo `net10.0` | `RTCPeerConnection`, DTLS-SRTP, SCTP e ICE/STUN/TURN; mídia requer pipeline/encoder separado | Transporte gerenciado publicou como EXE único no probe. A licença da tag contém BSD-3-Clause **mais restrição geográfica/de uso**, e FFmpeg é LGPL-2.1 | Candidato técnico, bloqueado para produto até revisão jurídica e gates de mídia/interoperabilidade |
| Microsoft MixedReality-WebRTC 2.x | Repositório arquivado e stack/documentação baseada em VS 2019/.NET Core 3.0 | Vídeo e data channels com libwebrtc nativa; H.264 acelerado documentado apenas para UWP | DLL nativa e pacotes antigos; MIT/avisos de terceiros | Rejeitada por manutenção e incompatibilidade não validada com .NET 10/portable |
| Microsoft WinRTC | Sem release NuGet estável documentada e sem evidência de manutenção adequada ao ciclo do produto | Wrapper de libwebrtc com vídeo/data | Build nativo complexo; empacotamento não verificado | Rejeitada nesta fase |

Uma nova consulta às fontes oficiais em 2026-11-29 confirmou que `10.0.17`
continua a versão estável do SIPSorcery; `10.0.18-pre` e `10.0.19-pre` são
pré-releases e não foram usadas. A licença atual continua com a restrição adicional,
portanto não houve mudança que permita aprovação técnica/jurídica automática.

## Spike reproduzível

O código está em `docs/adr/spikes/webrtc-sipsorcery/` e fixa o pacote e todas as
dependências transitivas em `packages.lock.json`. Em Windows x64, com SDK
10.0.204, foram executados:

```powershell
dotnet restore .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj --use-lock-file
dotnet run --project .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj --no-restore
dotnet restore .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj -r win-x64 --use-lock-file
dotnet publish .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true --no-restore
dotnet list .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj package --vulnerable --include-transitive
```

Resultados observados em 2026-11-29:

- restore e compilação concluídos;
- dois peers no mesmo processo completaram offer/answer, trickle ICE, DTLS/SCTP e
  chegaram ao estado `connected`;
- seis candidatos ICE do tipo `host` foram emitidos com a lista `iceServers` vazia;
- canais confiável/ordenado e não ordenado com zero retransmissões abriram e
  trocaram mensagens nos dois sentidos de sinalização;
- publish atualizado gerou um EXE autocontido único de 84.792.337 bytes, além do PDB;
- a fonte NuGet consultada não reportou vulnerabilidades conhecidas para o grafo;
- a primeira tentativa de publish com `--no-restore` falhou por ausência do alvo
  `net10.0/win-x64`; o restore explícito por RID corrigiu a preparação do build.

Esse probe não usou captura de rede; configuração vazia e candidatos host-only não
provam, isoladamente, ausência absoluta de consulta externa. Também não testou
navegador/libwebrtc, dois computadores offline, TURN, vídeo, H.264, captura DXGI,
qualidade, carga, NAT/CGNAT nem VM limpa. O EXE único do probe não prova que o
pipeline final de mídia será single-file.

## Decisão

WebRTC é a decisão arquitetural para mídia P2P e canais de dados.

Em 2026-11-29 o responsável pelo produto aprovou a **opção A**: uso do SIPSorcery
10.0.17, com a distribuição restrita ao mercado brasileiro e a cláusula de restrição
da licença incluída no EULA. Foi lida a licença da tag v10.0.17. A seção 2
("Additional Use Restriction") proíbe uso, modificação e distribuição em Israel e
nos Territórios Ocupados, e também proíbe qualquer uso que promova as políticas
de apartheid do Estado de Israel. O texto não contém obrigação expressa de repassar
a cláusula a terceiros, mas a opção A a inclui no EULA por decisão do produto. A
decisão é do responsável pelo produto e não substitui parecer jurídico formal.

Condições obrigatórias da aprovação (ver `docs/legal/licensing-conditions.md`):

1. Distribuição apenas no Brasil, com a cláusula de restrição reproduzida no EULA.
2. Não referenciar `SIPSorceryMedia.FFmpeg` (LGPL-2.1), porque a cláusula 10 da
   LGPL pode conflitar com a restrição adicional. O encoding deve usar Media
   Foundation, conforme o README.
3. Declarar a licença no SBOM como não-OSI (BSD-3-Clause com restrição adicional).
4. Manter a biblioteca isolada em `Ajp.Remote.Transport`, atrás de `IPeerTransport`,
   para permitir a substituição (opção B) sem alterar UI e Core.

O pacote pode ser referenciado somente pelo projeto Transport, com a versão fixada
no lock file, para implementar e medir os gates abaixo. Nenhum release, piloto ou
distribuição pode ocorrer antes que os gates 2–7 passem. MixedReality-WebRTC e
WinRTC não avançam.

## Integração no produto (2026-11-29)

`SipSorceryPeerTransport` (em `src/Ajp.Remote.Transport/WebRtc/`) implementa
`IPeerTransport`. O contrato foi estendido com offer/answer, candidatos locais,
canais de controle e de ponteiro e filas limitadas. Evidências por testes
automatizados em Windows 11 (loopback, mesmo host):

- **Verificação DTLS da biblioteca:** com a fingerprint do SDP adulterada, o lado
  que a recebe vai para `failed`, mas o outro lado chegou a `connected`
  (`SipSorceryDtlsFingerprintProbeTests`). Por isso o transporte encerra a sessão
  em qualquer `failed`, `disconnected` ou `closed` e no fechamento de canal. Parar
  um lado leva o outro a `Faulted` e fecha suas filas.
- **Vínculo com a sinalização:** a fingerprint do SDP precisa ser igual ao campo
  autenticado `DtlsFingerprintSha256`. SDP sem fingerprint, com algoritmo que não
  seja SHA-256 ou com fingerprints divergentes é rejeitado. `Connected` exige que
  `RemotePeerDtlsFingerprint` confira com o valor esperado e que os dois canais
  estejam abertos.
- **LAN offline:** nenhum servidor ICE. Só são aceitos candidatos UDP `host` com IP
  literal privado ou loopback, nos candidatos locais emitidos, nos remotos recebidos
  e nas linhas `a=candidate` do SDP remoto. Nomes mDNS `.local`, `srflx`, `relay`,
  TCP e IP público são recusados. O pacote traz `DnsClient` e `Makaretu.Dns.Multicast`
  como dependências transitivas, e a ausência de consulta externa ainda precisa de
  captura de rede (gate 3).
- **Achado:** no lado que responde, o SIPSorcery 10.0.17 reporta os dois canais
  remotos como ordenados e confiáveis, sem expor os parâmetros DCEP. O perfil não
  ordenado e sem retransmissão é garantido por quem cria o canal (o técnico, que
  é quem envia ponteiro). O lado que responde valida apenas rótulo e unicidade e
  recusa qualquer outro canal.
- **Limites:** mensagem de até 16 KiB, fila de controle limitada (um overflow
  encerra a sessão, porque não se perde tecla silenciosamente) e fila de ponteiro
  com descarte dos eventos mais antigos.
- **Guarda de licença:** a CI e `scripts/verify.ps1` falham se
  `SIPSorceryMedia.FFmpeg` aparecer ou se SIPSorcery for referenciado fora de
  `Ajp.Remote.Transport`.

Ainda não há vídeo, interoperabilidade com navegador, teste com dois PCs, TURN nem
VM limpa. Os gates 2–7 continuam abertos, e o gate 7 está parcialmente coberto
pelos testes acima.

## Gates antes de aceitar SIPSorcery ou alternativa

1. ~~Aprovação da licença completa da tag e das dependências.~~ Atendido em 2026-11-29
   pela opção A do responsável pelo produto, sob as condições acima.
2. Interoperabilidade com libwebrtc/browser para oferta, resposta, trickle ICE,
   DTLS fingerprint e os dois perfis de data channel. Loopback SIPSorcery↔SIPSorcery
   já passou, mas não satisfaz interoperabilidade independente.
3. Teste em dois PCs/VMs LAN com internet desligada e captura de rede demonstrando
   ausência de DNS público/endpoint externo. O loopback host-only é evidência parcial.
4. Teste TURN gerenciado com credenciais temporárias, sem segredo em log.
5. Integração de frames DXGI com encoder H.264 licenciado, medindo 1080p/30 em
   hardware Windows real; avaliar Media Foundation antes de FFmpeg.
6. Publish autocontido x64 e execução em VM Windows limpa como usuário padrão,
   inventariando DLLs, extração temporária, licenças e SBOM.
7. Revisão de segurança de DTLS/SRTP, validação do fingerprint sinalizado,
   limites de fila/mensagem, descarte e encerramento imediato após revogação.

## Consequências

- A fase 1 entrega contratos e uma fronteira de transporte, não controle remoto.
- LAN continua prioritária e independente da internet; nenhuma configuração
  padrão incluirá STUN/TURN.
- O pipeline de mídia permanece uma decisão separada; o pacote base não codifica
  sozinho frames DXGI em H.264.
- A restrição de licença nunca será descrita apenas como BSD. Ela restringe o
  mercado ao Brasil e pode gerar questionamentos em auditorias enterprise de SBOM.
  A substituição continua sendo o plano de saída se esse risco se materializar.

## Reconciliação da proposta da fase 2 com a especificação

Foram incorporadas somente decisões compatíveis com o README:

- WebRTC P2P com DTLS-SRTP/SCTP como arquitetura de transporte;
- LAN offline com ICE host-only, sem STUN, TURN ou Cloudflare;
- WAN por ID com sinalização Cloudflare e Cloudflare Realtime TURN gerenciado apenas
  como fallback, com credenciais temporárias;
- canal confiável/ordenado apenas para teclas e botões, e canal não ordenado com
  descarte de eventos antigos apenas para movimento do ponteiro;
- metas de latência, bitrate e 1080p/30 permanecem metas de medição do README, não
  promessas de produto.

Foram rejeitados ou adiados por conflito de escopo: clipboard, transferência de
arquivos, áudio, shell, gravação, serviço Windows, acesso não assistido, login/UAC
secure desktop, persistência automática, coturn/VPS próprio, STUN/TURN na LAN e
MVP multiplataforma. O MVP permanece Windows x64, assistido, portátil e visível.

## Evidências primárias

- [SIPSorcery 10.0.17 no NuGet](https://www.nuget.org/packages/SIPSorcery/10.0.17)
- [SIPSorceryMedia.Windows 10.0.17 no NuGet](https://www.nuget.org/packages/SIPSorceryMedia.Windows/10.0.17)
- [README e exemplos oficiais do SIPSorcery](https://github.com/sipsorcery-org/sipsorcery/tree/v10.0.17)
- [Licença completa da tag v10.0.17](https://github.com/sipsorcery-org/sipsorcery/blob/v10.0.17/LICENSE.md)
- [MixedReality-WebRTC oficial](https://github.com/microsoft/MixedReality-WebRTC)
- [WinRTC oficial](https://github.com/microsoft/winrtc)
