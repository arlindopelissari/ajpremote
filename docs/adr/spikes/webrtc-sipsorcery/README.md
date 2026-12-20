# Spike SIPSorcery 10.0.17

Este probe deliberadamente não implementa transporte do produto. Ele verifica, sem
servidores ICE externos, se o pacote estável restaura/compila/executa em .NET 10 e
se dois peers no mesmo processo completam ICE host-only, DTLS/SCTP, trickle ICE e
troca de mensagens em dois perfis de data channel.

```powershell
dotnet restore .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj --locked-mode
dotnet build .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj -c Release --no-restore
dotnet run --project .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj -c Release --no-build
dotnet restore .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj -r win-x64 --locked-mode
dotnet publish .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true --no-restore
dotnet list .\docs\adr\spikes\webrtc-sipsorcery\WebRtcSpike.csproj package --vulnerable --include-transitive
```

Resultado observado em 2026-11-29: dois peers conectaram, emitiram seis candidatos
ICE do tipo `host`, abriram canais confiável/ordenado e não ordenado com zero
retransmissões, e trocaram mensagens. O publish single-file produziu EXE de
84.792.337 bytes mais PDB. A auditoria NuGet não reportou vulnerabilidades conhecidas.

O teste não é captura de rede e não prova ausência absoluta de consultas externas;
a evidência é a configuração ICE vazia e a ausência de candidatos `srflx`/`relay`.
Também não prova interoperabilidade com navegador/libwebrtc, dois computadores com
internet desligada, TURN, vídeo, captura, encoding H.264, desempenho ou execução em
VM Windows limpa. Esses itens continuam gates explícitos no ADR.
