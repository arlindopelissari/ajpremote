# ADR 0005: conexão por ID, sem login, por túnel cego

- **Status:** aceito (o responsável pelo produto escolheu "sem login")
- **Data:** 2026-12-18
- **Substitui:** as partes do ADR 0002 e da especificação que exigiam OIDC, MFA, RBAC e tenants na WAN

## Decisão

1. Todo PC faz apenas conexões de **saída** (WSS) até o Worker. Não há porta aberta, regra de firewall nem privilégio de administrador.
2. A identidade é uma chave P-256 gerada no PC. O servidor associa a chave a um ID aleatório de 12 dígitos. O ID é só um endereço.
3. Cada conexão exige assinar um desafio de uso único, ligado ao papel e aos dois IDs.
4. O Durable Object do ID chamado abre um túnel de bytes. Dentro dele, os aplicativos fazem o **mesmo TLS mútuo, pareamento e consentimento da rede local**. O servidor não lê nem altera a sinalização, e a tela trafega por WebRTC entre os PCs.
5. O aplicativo guarda a chave de cada ID e recusa a conexão se ela mudar.
6. Antes do aceite, quem chama não recebe o nome do PC nem do usuário.

## Proteções contra abuso

- Limites por IP e por par de IDs; no máximo 4 chamadas simultâneas por ID; 2 MB por túnel.
- ID desligado e ID inexistente dão a mesma resposta.
- A janela de pedido mostra o ID verificado, avisa que o nome pode ser falso e alerta sobre golpes.
- O servidor pode bloquear um ID (`status = 'blocked'`).

## Riscos aceitos

- **Golpe do falso suporte:** sem contas, qualquer pessoa pode enviar pedidos e não há cadastro para responsabilizar. O consentimento é a principal barreira.
- **Primeiro contato:** o servidor informa qual chave pertence ao ID. Um servidor comprometido poderia trocar a chave na primeira conexão; nas seguintes, a troca é detectada.
- **Bloqueio contornável:** quem for bloqueado pode gerar outra chave e outro ID.
- **Retransmissor (TURN):** sem login, terceiros poderiam consumir a cota paga. Exige limite de gasto antes de ser ativado.
- O STUN (`stun.cloudflare.com`) vê o IP público dos dois PCs, depois do aceite. Os dois lados também passam a conhecer o IP um do outro.
- O limite de tentativas da Cloudflare é aproximado e aplicado por região.

## Acesso com senha

Continua pendente. Sem login, uma senha exposta a qualquer ID da internet aumenta o risco e exige projeto próprio.
