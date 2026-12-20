# ADR 0004: aplicativo único, portátil e com copiar e colar

- **Status:** aceito (pedido do responsável pelo produto)
- **Data:** 2026-12-18

## Decisão

1. Um só executável acessa e é acessado. `src/Ajp.Remote.Operator` sai da solução. "Cliente" e "técnico" continuam como papéis no protocolo.
2. A distribuição principal é portátil: um arquivo autocontido, `asInvoker`, sem instalação, serviço ou inicialização automática. `scripts/publish-portable.ps1` gera o arquivo. As bibliotecas nativas do WPF são extraídas para `%TEMP%\.net` do próprio usuário.
3. Copiar e colar usa o escopo `shareClipboard`, concedido pelo cliente em cada sessão e desmarcado por padrão:
   - somente texto, até 256 KB, nos dois sentidos, por data channel próprio;
   - o que foi copiado antes da sessão nunca é enviado;
   - o conteúdo marcado como privado pelo programa de origem (gerenciadores de senha) não é enviado;
   - o texto do técnico só sai quando a janela da tela remota está ativa;
   - a permissão é verificada antes de cada bloco enviado e em cada bloco recebido; o conteúdo não é registrado em log.

## Consequências

- Uma senha copiada de um programa que não a marca como privada será enviada. O pedido de acesso avisa isso.
- O Worker ainda recusa `shareClipboard`. O suporte na WAN exige mudar contrato, validação e coluna no D1.
- **Firewall sem administrador:** o aplicativo roda sem privilégio, mas o Windows só libera conexões de *entrada* com autorização de um administrador. Na LAN, um PC sem essa liberação consegue acessar outros, mas pode não conseguir ser acessado. O firewall não deve ser contornado. As opções são a conexão iniciada pelo PC que pede ajuda, ainda não aprovada, e a WAN por ID, que só usa conexões de saída.
