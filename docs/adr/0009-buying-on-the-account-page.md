# ADR 0009: compra da assinatura na página "Minha conta"

- **Status:** aceito no código, revisado por um revisor de segurança independente e testado com um Mercado Pago simulado. Ainda não publicado nem testado com o Mercado Pago de teste real.
- **Data:** 2026-12-21

## Contexto

O responsável pelo produto achou a página `/conta` (ADR 0008) sem vida e pediu que o cliente possa comprar a assinatura nela. O Mercado Pago foi o meio de pagamento escolhido. Preços: R$ 69 por mês e R$ 599 por ano, por dispositivo. A partir de 2 dispositivos, há 3% de desconto sobre o total. Não há período de teste.

## Decisão

1. **Checkout Pro pela API de Orders** (`POST /v1/orders`, com `processing_mode: manual`):
   - o cliente paga na página do Mercado Pago, por Pix, cartão ou boleto;
   - o DeskLume nunca vê nem guarda dados de cartão.
2. **O servidor decide tudo:**
   - os preços ficam na tabela `plans`, em centavos;
   - o total é calculado no servidor: preço × dispositivos × 0,97 a partir de 2, arredondado uma vez;
   - o servidor cria o pedido com `X-Idempotency-Key` e `external_reference` iguais ao id da compra (`purchases.id`);
   - só devolve à página um `checkout_url` em `https`, num domínio do Mercado Pago.
3. **Confirmação sem confiar no retorno:**
   - os parâmetros que o Mercado Pago coloca no endereço de volta só fazem a página pedir uma conferência;
   - `POST /v1/account/checkout/confirm` não recebe ids: confere as compras abertas **do próprio cliente**, consultando `GET /v1/orders/{id}`;
   - a compra só conta como paga se tudo bater: mesmo id, mesmo `external_reference`, mesmo total, moeda BRL (quando informada), `status: processed` e `status_detail: accredited`.
4. **O período é liberado uma única vez:**
   - numa só transação (`batch` do D1), a compra passa de `created` para `paid` e recebe um valor único (`grant_nonce`);
   - a assinatura só é alterada se esse valor for o da conferência atual;
   - assim, duas conferências ao mesmo tempo liberam o período só uma vez.
5. **Renovação e mudança de plano** (o servidor calcula o valor; a página mostra antes, por `GET /v1/account/quote`):
   - **mesmo plano e mesmos dispositivos:** o período inteiro é somado ao fim do atual, em meses de calendário;
   - **mais dispositivos no mesmo plano:** o cliente paga a diferença proporcional ao tempo que falta (diferença do total × tempo restante ÷ 30 dias ou 365 dias), e a validade continua a mesma;
   - **do Mensal para o Anual** (com os mesmos dispositivos ou mais): o tempo que falta do plano atual vira crédito, descontado do anual. O novo ano começa no dia do pagamento;
   - cobrança mínima de R$ 1,00 numa mudança perto do fim do período;
   - **reduzir** (menos dispositivos, ou do Anual para o Mensal): só quando o período acabar, ou pelo suporte. O servidor recusa com `downgrade`;
   - **crédito maior que o plano novo** (mensal renovado muito à frente): recusado com `plan_change` e tratado pelo suporte;
   - a mudança só é aplicada se a assinatura ainda estiver igual à do cálculo (mesmo plano, dispositivos e validade). Se ela mudou antes do pagamento, a compra fica `paid` com o registro `paid_not_granted` para o suporte;
   - uma assinatura vencida é substituída pela nova compra, de qualquer plano.
6. **Pix e boleto pagos depois:**
   - o cron diário confere até 50 compras abertas, começando pelas conferidas há mais tempo;
   - uma compra só é encerrada quando o próprio Mercado Pago diz que o pedido foi cancelado ou expirou. Sem resposta dele, ela só é abandonada depois de 30 dias, com registro `expired_unconfirmed`;
   - uma compra ainda sem pedido só é cancelada 5 minutos depois de iniciada, porque o pedido pode estar sendo criado;
   - a página também tem o botão "Já paguei, verificar de novo".
7. **Limites:**
   - todas as rotas de compra exigem sessão e origem do próprio site e passam pelo limite das contas (`AUTH_LIMIT`);
   - no máximo 5 compras iniciadas por hora por cliente;
   - a mesma compra é conferida no máximo a cada 30 s.
8. **Configuração:**
   - segredo `MERCADOPAGO_ACCESS_TOKEN`; sem ele, a página mostra que as compras estão indisponíveis;
   - `PAYMENT_MODE` diferente de `live` mostra o aviso "Modo de teste, sem cobrança real". Está `test` em todos os ambientes até haver um token de produção;
   - **em produção no modo de teste, só os e-mails do segredo `PAYMENT_TEST_EMAILS` podem comprar.** Assim ninguém ganha assinatura de verdade com os cartões de teste públicos do Mercado Pago;
   - cada compra guarda o modo em que foi feita (`live_mode`). Uma compra de teste nunca libera período num servidor que cobra de verdade, nem o contrário;
   - `MERCADOPAGO_API_BASE` só existe para os testes.
9. **Página nova:**
   - painel da marca e cartão de entrar e criar conta;
   - tela da conta com a situação da assinatura, os dias restantes e o download;
   - escolha de plano e de dispositivos, com resumo do total e o desconto à mostra;
   - mantém a política de conteúdo restrita: sem script nem estilo embutidos, e o script só escreve texto (`textContent`).

## Correções da revisão de segurança

A revisão não achou caminho para conseguir assinatura sem pagar nem para confirmar a compra de outro cliente. Corrigido:

- compras pagas tarde (boleto) eram encerradas sem consultar o Mercado Pago, e o pagamento se perdia;
- o token de teste em produção permitiria assinatura de graça com cartões de teste;
- uma conferência simultânea podia cancelar uma compra cujo pedido ainda estava sendo criado;
- o valor era comparado como texto. Agora é comparado em centavos e aceita `69`, `"69"` e `"69.00"`;
- uma falha numa compra interrompia a conferência das outras;
- uma falha numa tarefa do cron impedia as seguintes;
- o limite de 5 compras por hora não era atômico;
- agora só pode haver 1 assinatura ativa por cliente (índice único).

Ficou como está:

- **Duas compras abertas ao mesmo tempo** (por exemplo, renovação e mudança de plano): a que for paga por último pode não se aplicar e fica com o registro `paid_not_granted` para o suporte.
- **Meses de calendário do SQLite:** 31/01 + 1 mês dá 03/03, ou seja, até 3 dias a mais para o cliente.
- **`processing_mode: manual`:** é o que a documentação do Checkout Pro com Orders mostra, mas só a compra no Mercado Pago de teste real vai confirmar o fluxo.

## Consequências e riscos

- **Reembolso e estorno não tiram o período.** Por enquanto, o suporte faz isso à mão. Falta tratar `refunded` e as contestações.
- **Sem webhook ainda.** A liberação depende do retorno à página ou do cron diário: um Pix pago sem voltar à página pode levar até 1 dia. Próximo passo: webhook do tópico "Order", com validação de `x-signature`. O segredo é gerado no painel do Mercado Pago.
- **Não é assinatura recorrente.** Cada período é uma compra avulsa. A cobrança automática (`/preapproval`) fica para depois.
- O e-mail do cliente vai ao Mercado Pago como `payer.email`. Isso é necessário para o pagamento e deve constar da política de privacidade.
- A resposta do Mercado Pago não é registrada nos logs, porque pode ter dados do cliente; só o status HTTP.

## Testes

Em `cloudflare/test/payments.test.ts` (18 testes), com o Mercado Pago simulado:

- totais com desconto;
- lista de planos;
- pedido criado com o nosso preço;
- nada liberado antes do pagamento;
- liberação única, mesmo com duas conferências simultâneas;
- renovação somando 12 meses;
- preço do upgrade (diferença proporcional e crédito), recusa de plano menor e upgrade calculado sobre uma assinatura que mudou;
- recusa de valor ou referência diferentes;
- compra de outro cliente;
- validação de entrada, sessão e origem;
- endereço de pagamento fora do Mercado Pago;
- falha do Mercado Pago;
- liberação pelo cron;
- valor em outros formatos;
- pagamento compensado dias depois;
- abandono só após 30 dias;
- compra com pedido em criação;
- restrição do modo de teste em produção;
- modo de teste e real separados;
- 1 assinatura ativa por cliente.
