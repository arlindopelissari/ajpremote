# ADR 0002 — contratos de sinalização v1

- Status: aceito para scaffold da fase 1
- **Atualização (2026-12-18):** a WAN segue o ADR 0005 (sem login, com túnel). O envelope v1 continua, mas trafega dentro do túnel.
- Data: 2026-11-29

## Decisão

Os contratos canônicos são `Schemas/openapi.v1.yaml`,
`Schemas/signaling-envelope.schema.json` e os tipos C# do projeto
`Ajp.Remote.Protocol`. O JSON é estrito, camelCase, rejeita membros desconhecidos
e limita envelope a 64 KiB.

O envelope contém somente `version`, `type`, `sessionId`, `messageId` e `payload`.
Ator e tenant são derivados da autenticação validada pelo receptor e não podem ser
declarados no payload. `messageId` participa da proteção contra replay no backend;
o schema sozinho não implementa armazenamento de nonce, rate limit ou máquina de
estados.

Permissões são uma lista sem duplicatas com `viewScreen` e `controlInput`; controle
exige também visualização. Autorização de controle depende cumulativamente de
sessão `connected`, consentimento vigente e escopo ativo, avaliados com o relógio
do servidor. O ID público de 12 dígitos é endereço e nunca credencial.

SDP e credenciais permanecem dados sensíveis: são transportados quando necessário,
mas não devem aparecer em logs. Os DTOs que contêm token/credencial sobrescrevem
`ToString()` para não expor os valores; isso é defesa adicional, não substitui
redação estruturada.

## Consequências

- Mudanças incompatíveis exigem nova versão do protocolo.
- Todos os receptores devem validar tamanho antes de desserializar, tipo/payload,
  membership, tenant, replay, frequência, expiração e transição de estado.
- O schema não autoriza implementação WAN antes de OIDC/RBAC/isolamento tenant.
