# ADR 0012: novo nome, Deskfly

- **Status:** aceito no código e testado. Ainda não publicado.
- **Data:** 2026-12-24

## Contexto

O programa se chamava DeskLume desde 2026-12-19, e antes AJP Remote. A empresa escolheu **Deskfly**, um nome mais fácil de guardar. Já existem cópias da versão 0.15.0 em uso, com ID, conta e início automático com o Windows. A troca não pode fazer ninguém perder o ID nem a licença.

## Decisão

1. **Muda o que o usuário vê:** títulos das janelas, ícone da bandeja, arquivo `Deskfly.exe`, mensagens, e-mails, página `/conta`, painel `/admin`, título das compras no Mercado Pago e o anúncio padrão do plano Free (migração `0008_rename_deskfly.sql`, que só troca o texto se ninguém o editou).
2. **Download:** o endereço novo é `/deskfly.exe`. `/desklume.exe` e `/ajpremote.exe` continuam funcionando, para links já enviados.
3. **ID do PC:** a pasta passa a ser `%LOCALAPPDATA%\Deskfly`. Na primeira abertura, o perfil é **copiado** de `DeskLume` (ou de `AJP Remote`) e o ID continua o mesmo. A pasta antiga não é apagada.
4. **Uma janela só:** a pasta padrão continua usando o mesmo nome de trava do DeskLume. Se uma cópia antiga estiver aberta, abrir o Deskfly mostra a janela que já está aberta, em vez de abrir uma segunda com o mesmo ID.
5. **Início com o Windows:** ao abrir, o Deskfly troca a entrada antiga (`DeskLume` ou `AJP Remote`) pela nova e apaga a cópia antiga instalada, quando ela não está em uso.
6. **Não mudam:** textos internos que entram em assinaturas e na conexão (`desklume-app-v1`, `desklume-license`, `desklume-h264`, `desklume-admin-totp`, `ajp-remote-v1`), o identificador do anúncio padrão, a pasta e o nome do projeto no código (`Ajp.Remote.*`) e o endereço `remote.ajptech.com.br`. Trocá-los faria as versões antigas pararem de conversar com o servidor, ou exigiria configurar a 2ª etapa do painel de novo.

## Consequências e riscos

- **DeskLume aberto em segundo plano:** quem usa o início com o Windows precisa sair do DeskLume antigo (ícone perto do relógio, Sair) antes de abrir o Deskfly pela primeira vez; senão, abre a janela antiga.
- **Nome registrado:** verificar o nome Deskfly no INPI e possíveis produtos com o mesmo nome antes do lançamento comercial.

## Testes

- Servidor: 79 de 79, com a migração 0008 aplicada e os textos novos (inclui os 2 testes do QR code do painel, que entrou nesta mesma versão).
- QR code: 17 códigos gerados, de 1 a 300 caracteres, lidos corretamente por um leitor independente (jsQR, usado só na verificação, fora do projeto).
- .NET: 152 no total, nenhum com falha e 3 ignorados (precisam de servidor real).
- Manual com o aplicativo compilado e pastas de teste (`--data`): o perfil criado na pasta `DeskLume` foi copiado para `Deskfly` com o mesmo conteúdo, e a pasta antiga ficou intacta.
- **Não testado:** troca da entrada de início com o Windows num PC com o DeskLume instalado.
