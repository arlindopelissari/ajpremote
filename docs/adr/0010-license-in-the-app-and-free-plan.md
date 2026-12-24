# ADR 0010: licença no aplicativo e plano Free com pausas

- **Status:** aceito no código e testado de ponta a ponta com o servidor local e duas a quatro cópias do aplicativo. Ainda não publicado.
- **Data:** 2026-12-21

## Contexto

A compra já funciona na página `/conta` (ADR 0009), mas o aplicativo ainda não sabia da assinatura. O plano (`docs/deskfly/plano.md`, etapas 4 e 5) pede:
- login na conta dentro do aplicativo;
- licença assinada pelo servidor;
- limite de PCs por assinatura;
- conferência da licença antes de cada conexão;
- plano Free com pausas e anúncios.

## Decisão

1. **Login nas Configurações, em "Conta e plano".**
   - O aplicativo envia o e-mail e a senha ao servidor uma vez, por HTTPS, e não guarda a senha.
   - O servidor devolve um token de sessão do aplicativo (30 dias, renovados a cada uso) e a licença.
   - O token fica no perfil, cifrado com o DPAPI do usuário do Windows, junto com a identidade.
2. **Cada pedido é assinado pela chave do PC**, a mesma que gera o ID.
   - Texto assinado: `desklume-app-v1\n{ação}\n{ID}\n{hora}\n{extra}`.
   - A hora pode diferir do servidor em até 1 hora.
   - Um token ou uma licença copiados para outro PC não funcionam.
3. **O servidor decide e assina a licença** (ECDSA P-256, segredo `LICENSE_SIGNING_KEY`).
   - Estados: `free`, `active`, `expired` e `device_limit`.
   - O conteúdo traz o PC, o plano, as vagas, o vencimento, a hora de emissão, quando conferir de novo (6 horas) e a tolerância sem servidor (7 dias).
   - O aplicativo só confere a assinatura com a chave pública embutida (`DeskflyLicenseKey` no csproj, antes `DeskLumeLicenseKey`) e o ID do PC.
4. **Relógio que não volta.**
   - O aplicativo guarda a maior hora já vista, então atrasar o relógio do Windows não estende a licença.
   - Uma resposta nova do servidor corrige um relógio adiantado.
5. **Vagas.**
   - Cada PC de onde se conecta ocupa uma vaga; o PC acessado não ocupa.
   - A vaga é tomada num único lote de comandos no banco, então dois logins ao mesmo tempo não passam do limite.
   - Um PC só passa de uma conta para outra se houver vaga na nova.
   - Sem vaga, o aplicativo lista os PCs em uso e oferece "Desconectar" e "Assinar ou comprar vagas".
   - Desconectar encerra o login daquele PC.
   - São no máximo 10 trocas em 30 dias, porque um PC desconectado e sem internet ainda usa a licença guardada até o fim da tolerância.
6. **Conferência antes de cada conexão.**
   - A licença é conferida ao abrir o programa, a cada 15 minutos, quando passa da hora de conferir, e antes de cada conexão (até 4 segundos).
   - Servidor fora do ar ou lento nunca impede a conexão: vale a licença guardada.
7. **Plano Free com pausas.**
   - Vale só para quem conecta; o PC acessado nunca é bloqueado.
   - A cada 5 minutos de sessão (regra `free_policy` no banco), a tela remota fica coberta por um anúncio, e o mouse e o teclado param.
   - Duração: 10, 20, 30, 50, 180 e depois 360 segundos, informada pelo servidor (`POST /v1/free-usage`). O servidor guarda a contagem, então reabrir o programa não zera a sequência; ela volta ao início depois de 24 horas sem pausas.
   - Sem servidor, o aplicativo usa a própria contagem e as regras embutidas.
   - "Encerrar" continua disponível. Um problema na licença ou no anúncio nunca derruba a sessão.
8. **Anúncios desenhados pelo próprio aplicativo.**
   - Só título, texto e um botão, sem HTML, JavaScript nem imagem remota.
   - O botão abre no navegador apenas endereços `https` do domínio `ajptech.com.br` ou do servidor configurado.
   - Os anúncios vêm da tabela `campaigns`, e há um anúncio padrão embutido.

## Rotas novas

| Rota | Acesso |
|---|---|
| `GET /v1/free-policy`, `GET /v1/campaigns` | Público |
| `POST /v1/licenses/activate` | E-mail, senha e prova do PC; limite de login |
| `POST /v1/licenses/verify` | Token e prova do PC |
| `POST /v1/licenses/release` | Token e prova do PC; limite de login |
| `POST /v1/free-usage` | Prova do PC |

Migração `0006_app_license_and_free.sql`: tabelas `app_sessions`, `customer_devices`, `free_usage`, `campaigns` e `settings`. O cron diário apaga as sessões vencidas.

A página `/conta` passa a mostrar "X de N em uso" com os PCs que ocupam vaga.

## Correções da revisão de segurança

Um revisor independente não achou forma de burlar o login nem de tomar vagas de outra conta. Corrigido e testado:

- Trocar a senha pela recuperação agora também tira a conta de todos os PCs do aplicativo.
- PC com ID temporário não entra na conta (`temporary_device`), e o cron libera vagas de IDs que foram apagados.
- Sair da conta no próprio PC nunca é bloqueado nem conta no limite de trocas. O limite de 10 trocas é conferido no mesmo comando que libera a vaga.
- `verify` e `free-usage` usam o limite por rede (`limiterKey`), como o login.
- No aplicativo, falhas inesperadas da chave do PC viram mensagem em vez de fechar o programa, e a pausa sempre termina, mesmo se algo falhar ao montá-la.

Não corrigido:

- **Conta bloqueada distinguível.** Uma conta bloqueada por senhas erradas responde "muitas tentativas", e um e-mail inexistente responde "senha errada". Isso permite descobrir contas, mas devagar, por causa dos limites por e-mail e por rede. O comportamento já existia no login da página.
- **Vagas acima do limite.** Se a assinatura cair para menos PCs, os que já ocupam vaga continuam ativos até saírem. Hoje a redução no meio do período não é permitida (ADR 0009).

## Consequências e riscos

- **Pular o anúncio.** A tela vai direto de um PC ao outro, então um aplicativo adulterado pode pular o anúncio e as pausas. Dá para dificultar, não impedir.
- **Uso sem internet.** Um PC sem internet usa a licença paga por até 7 dias depois da última conferência.
- **Troca da chave de assinatura.** Exige uma nova versão do aplicativo, porque a chave pública vai embutida.
- **Rede local.** Conexões pela rede local também têm pausas no Free; sem servidor, valem as regras embutidas.
- **Imagens.** As imagens dos anúncios (`image_url`) ainda não são exibidas; só o texto.

## Testes

- **Servidor** (`cloudflare/test/licenses.test.ts`, 12 testes):
  - licença Free assinada;
  - vagas e "Desconectar";
  - logins simultâneos que não passam do limite;
  - saída da conta;
  - recusas por assinatura falsa, relógio errado, token de outro PC e senha errada;
  - assinatura vencida;
  - troca de conta;
  - limite de trocas;
  - regra e anúncios públicos;
  - sequência das pausas;
  - ID temporário;
  - vaga de ID apagado;
  - saída da conta por nova senha.

  Total do servidor: 67 de 67.
- **Aplicativo:**
  - `LicensingTests` (Core): licença assinada pelo código do Worker, adulterações, datas e tolerância, relógio, pausas, anúncios e perfil;
  - `AccountServiceClientTests` (Transport): prova assinada, e-mail normalizado, erros e HTTPS.

  Total do .NET: 152 testes, com 3 ignorados porque precisam de servidor real.
- **Ponta a ponta**, com o servidor local (`wrangler dev`) e as cópias do aplicativo com `--data`:
  - senha errada recusada;
  - login no Free;
  - pausa depois de 60 s, com regra encurtada no banco local, e contagem de 8 s vinda do servidor;
  - "Encerrar" ativo durante a pausa;
  - assinatura com 2 vagas: o 3º PC fica sem vaga, desconecta outro e assume a vaga;
  - o PC desconectado sai da conta sozinho;
  - o PC com plano ficou 75 s conectado sem pausa.
