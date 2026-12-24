# Deskfly: arquitetura e plano

- **Data:** 2026-12-19
- **Situação:** em execução. Andamento por etapa na seção 7; detalhes em `docs/phase-2-progress.md`.
- **Premissa:** o Deskfly é a evolução comercial do AJP Remote. O mesmo código gera a versão instalada e a portátil.

## 1. Arquitetura

```mermaid
flowchart LR
  subgraph T[PC de quem conecta]
    A1[Aplicativo]
  end
  subgraph R[PC acessado]
    A2[Aplicativo] <--> S[Serviço do Windows<br/>só na versão instalada]
    S <--> H[Auxiliar na sessão ativa<br/>captura e entrada]
  end
  subgraph C[Cloudflare]
    API[API: contas, licenças, anúncios]
    REL[Túnel de conexão por ID]
    ADM[Painel administrativo]
    DB[(Banco D1)]
    IMG[(Imagens R2)]
  end
  PAY[Checkout do provedor]
  A1 -- HTTPS --> API
  A1 -- WSS --> REL
  A2 -- WSS --> REL
  S -- WSS --> REL
  A1 <-- tela e comandos, direto --> A2
  ADM --> API
  API --> DB
  REL --> DB
  API --> IMG
  PAY -- webhook assinado --> API
  A1 -- abre o navegador --> PAY
```

| Parte | Situação |
|---|---|
| Conexão por ID, túnel cego, chaves e consentimento | Pronta |
| Tela, mouse, teclado e texto copiado | Pronta, com H.264 (captura GDI, só o monitor principal) |
| ID fixo, início com o Windows e ícone | Pronta, por usuário |
| Serviço, instalador, atualização automática | Nova |
| Contas, licenças, anúncios, checkout | Pronta (ADRs 0008 a 0010); painel administrativo pronto e testado, ainda não publicado (ADR 0011) |
| Senha de acesso, 2FA, perfis, arquivos, áudio, impressão | Nova |

**Regras da arquitetura**

1. O banco só é acessado pelos Workers. O aplicativo e o painel falam apenas com a API.
2. A senha de acesso ao PC nunca vai para o servidor, nem em hash.
3. O servidor decide a licença e assina a resposta. O aplicativo só confere a assinatura.
4. Falha em licença, anúncio ou painel não derruba uma sessão aberta.
5. O PC acessado sempre mostra que há uma sessão e sempre permite encerrá-la.

### Instalado e portátil

As regras são as mesmas para os dois: conta, licença, plano Free, anúncios, permissões, senha e histórico. A diferença vem do Windows, que só dá certos poderes a um serviço instalado por um administrador.

| Recurso | Portátil | Instalado |
|---|---|---|
| ID fixo, senha de acesso, perfis, licença, anúncios | Sim | Sim |
| Iniciar com o Windows | Depois que o usuário entra | Desde que o PC liga |
| Tela de login e tela bloqueada | Não | Sim |
| Controlar janelas de administrador (UAC) | Não | Sim |
| Ctrl+Alt+Del | Não | Sim |
| Reiniciar o PC | Sim, se a conta do Windows permitir | Sim |
| Reconectar após reiniciar | Só depois que o usuário entra | Sim |
| Atualização automática | Baixa, confere a assinatura e se substitui | Pelo serviço |

O portátil mostra essas opções desativadas, com o motivo e o botão "Instalar". Ao instalar, o ID e as configurações são aproveitados.

## 2. Tecnologias

| Área | Escolha | Motivo |
|---|---|---|
| Aplicativo, serviço e auxiliar | C#/.NET 10, WPF, Worker Service | Reaproveita o que existe |
| Vídeo | Captura DXGI e H.264 pelo Media Foundation | O JPEG atual é lento demais para vender |
| Instalador | Inno Setup | Telas próprias, português e perguntas na desinstalação. Confirmar a licença de uso comercial |
| API e túnel | Cloudflare Workers, TypeScript, Durable Objects | Já em produção |
| Banco e imagens | D1 e R2 | Sem servidor para manter |
| Senhas no servidor | Argon2id em WebAssembly | Deve exigir o plano pago do Workers, pois o gratuito limita muito a CPU por requisição. Medir antes |
| Assinatura da licença | ECDSA P-256 | Nativa no .NET e nos Workers |
| Painel | React e TypeScript, em endereço próprio | 2FA obrigatório para administradores |
| E-mail | Conta SMTP da empresa, com TLS | Credenciais no `.env` (desenvolvimento) e como segredo do Worker (produção). Nunca vão no aplicativo nem no repositório |
| Pagamento | Checkout hospedado pelo provedor | Nenhum dado de cartão passa por nós |
| API documentada | OpenAPI gerado a partir dos esquemas de validação | Documentação sempre igual ao código |

## 3. Banco de dados

| Tabela | Campos principais |
|---|---|
| `users` | id, nome, e-mail único, hash da senha, e-mail confirmado em, status |
| `user_totp` | usuário, segredo cifrado, códigos de recuperação em hash |
| `email_tokens` | hash do token, usuário, finalidade, validade, usado em |
| `user_sessions` | id, usuário, dispositivo, hash do token de renovação, família, validade, revogada em |
| `devices` (existe) | ID de 12 dígitos, chave pública, **usuário**, **nome amigável**, **versão**, status, datas |
| `plans` | id, nome, recursos, limite de dispositivos, ordem, ativo |
| `plan_prices` | plano, período, valor em centavos, vigência |
| `promotions` | plano, desconto, vigência, limite de uso |
| `licenses` | usuário, plano, status, início, validade, origem |
| `license_devices` | licença, dispositivo, vinculado em, removido em |
| `subscriptions` | licença, provedor, id externo, status, próxima cobrança |
| `payment_events` | id externo **único**, tipo, processado em |
| `free_usage` | dispositivo ou usuário, segundos usados, interrupções, último uso |
| `remote_sessions` | quem conectou, PC acessado, início, fim, perfil, motivo do fim |
| `campaigns` | textos, imagem, destino, vigência, público, plano, prioridade, versão mínima |
| `settings` | chave, valor, versão (intervalos, tolerância, tempos do Free) |
| `admins` | usuário, papel |
| `audit_log` | autor, ação, alvo, antes, depois, IP, data; só inclusão |

- Nunca entram no banco: senha de acesso ao PC, chave privada, imagens da tela, teclas, conteúdo copiado ou dados de cartão.
- IP e histórico são dados pessoais: têm prazo de retenção configurável e entram na Política de Privacidade (LGPD).

**Guardado só no PC**, criptografado: chave do dispositivo, verificador da senha de acesso, segredo do 2FA de acesso, IDs autorizados, perfis, última licença assinada, último anúncio e histórico local.

## 4. Instalação

1. Apresentação: nome, logotipo, versão e descrição.
2. Termos de Uso e Política de Privacidade; a versão aceita fica registrada.
3. Tipo: **padrão** ou **acesso não supervisionado**.
4. Opções: iniciar com o Windows, atalho na área de trabalho, atualização automática.
5. O Windows pede a confirmação de administrador.
6. Copia os arquivos para `Program Files`, registra o serviço e cria os atalhos.
7. Se encontrar um ID do portátil, aproveita esse ID. Se já houver um ID instalado, mantém.
8. No tipo não supervisionado, abre a tela para criar a senha. Sem senha, esse acesso continua desligado.

**Atualização:** baixa por HTTPS, confere a assinatura, troca os arquivos sem tocar na pasta de dados e volta à versão anterior se o serviço não iniciar.

**Desinstalação:** três perguntas separadas (configurações, identificador, credenciais), todas desmarcadas. Apagar o identificador pede uma segunda confirmação.

**Identidade em dois PCs**
- O arquivo é preso ao PC pela criptografia do Windows: copiado para outro, não abre.
- O backup é um arquivo protegido por senha. Restaurá-lo troca a chave no servidor, e a cópia antiga deixa de valer.
- Um PC clonado por imagem de disco é detectado quando os dois ficam conectados. O mais novo é recusado e recebe um aviso.

**Logs:** `%ProgramData%\Deskfly\logs`, sem senhas nem tokens.

## 5. Autenticação e licença

**Conta:** cadastro → e-mail de confirmação → login. Token de acesso de 15 minutos e de renovação de 30 dias, trocado a cada uso. O reuso de um token antigo encerra todas as sessões daquela família. Trocar a senha encerra as outras sessões. As respostas de login e recuperação não revelam se o e-mail existe.

**Licença**

```mermaid
sequenceDiagram
  participant A as Aplicativo
  participant L as API
  A->>L: verificar licença (token da conta + prova da chave do PC)
  L-->>A: resposta assinada, com validade e próxima verificação
  Note over A: confere a assinatura, o PC e a validade
  A--xL: sem internet
  Note over A: usa a última resposta assinada até o fim da tolerância
  Note over A: fim da tolerância: plano Free
```

- Estados do servidor: `active`, `expired`, `suspended`, `free`. O estado `unavailable` existe só no aplicativo, pois o servidor fora do ar não responde.
- Atrasar o relógio do PC não estende a licença: o aplicativo guarda a maior data já vista.
- A licença considerada é a de **quem conecta**.
- Comprar: o aplicativo abre o checkout, o provedor avisa a API por webhook assinado, e só então a licença é ativada. Detalhes em "Pagamento com Mercado Pago".

**Limite de PCs por login**

- A quantidade comprada é o número de PCs em que o login pode ficar ativo. Com 2 comprados, o terceiro é **bloqueado**.
- O PC acessado não ocupa vaga: conta só o PC de quem conecta.
- O PC bloqueado mostra quais estão em uso e oferece "Desconectar outro PC" e "Comprar mais". Sem entrar na conta, ele continua no Free.
- Ao fazer login, a API reserva a vaga numa única operação no banco. Dois logins ao mesmo tempo não passam do limite.
- A licença é verificada no login, ao abrir o programa, **antes de cada conexão** e durante a sessão, no intervalo definido pelo servidor.
- A vaga é presa à chave do PC, não ao nome. Copiar arquivos para outro PC não leva a vaga.
- Desconectar um PC libera a vaga. Sem internet, ele ainda pode usar a última licença assinada até o fim da tolerância; por isso o servidor limita quantas trocas podem ser feitas por mês.

**Senha de acesso ao PC**
1. Quem conecta digita ID e senha. Ela é verificada dentro do canal criptografado entre os PCs, com um método que não a revela nem a um servidor invadido (PAKE). A biblioteca precisa de um teste técnico antes.
2. Erros aumentam a espera e depois bloqueiam por um tempo, por ID e no total.
3. Se ligados, valem também o 2FA e a lista de IDs autorizados.
4. As permissões vêm do perfil gravado no PC acessado. Quem conecta não consegue ampliá-las.

### Perfis

| Permissão | Só ver | Suporte básico | Arquivos | Completo |
|---|---|---|---|---|
| Ver a tela, vários monitores | Sim | Sim | Não | Sim |
| Mouse e teclado | Não | Sim | Não | Sim |
| Copiar e colar | Não | Sim | Não | Sim |
| Transferir arquivos | Não | Não | Sim | Sim |
| Reiniciar e reconectar, Ctrl+Alt+Del, bloquear ao sair | Não | Não | Não | Sim |
| Ouvir o áudio, imprimir | Não | Não | Não | Sim |
| Microfone, alterar configurações, ocultar a tela | Não | Não | Não | Ligar à parte |

O perfil personalizado começa com tudo desligado.

### Interrupções do plano Free

- Valem só para **quem conecta**. O PC acessado nunca é bloqueado.
- Contam 5 minutos de sessão ativa e param sem sessão. Duração: 10, 20, 30, 50, 180 e depois 360 segundos.
- Durante a contagem, a tela remota fica coberta e os comandos param. **"Encerrar sessão" continua disponível**; o anúncio é que não pode ser fechado.
- O servidor guarda o contador, então reabrir o programa não zera a sequência.
- Limite técnico: a tela vai direto de um PC ao outro, portanto um programa adulterado pode pular o anúncio. Dá para dificultar, não impedir.

### Anúncios

O aplicativo mostra apenas texto, imagem e botão, desenhados por ele mesmo, sem HTML nem JavaScript. Confere HTTPS, domínio permitido, tamanho, tipo da imagem, datas e versão. Guarda o último anúncio válido e tem um padrão embutido. O checkout recalcula o preço.

## 6. Contratos da API

Prefixo `/v1`, JSON e HTTPS. Erros: `{ "error": { "code", "message" } }`. A especificação OpenAPI é publicada com a API.

| Método e rota | Função | Acesso |
|---|---|---|
| `POST /auth/register`, `/auth/confirm-email` | Cadastro e confirmação | Público, limitado |
| `POST /auth/login`, `/auth/refresh`, `/auth/logout` | Sessão | Público, limitado |
| `POST /auth/forgot-password`, `/auth/reset-password` | Recuperação | Público, limitado |
| `POST /auth/change-password` | Alteração | Conta |
| `GET /sessions`, `DELETE /sessions/{id}` | Ver e encerrar sessões | Conta |
| `GET /plans` | Planos e preços | Público |
| `POST /checkout` | Cria a compra e devolve o endereço | Conta |
| `POST /webhooks/payments` | Aviso do provedor | Assinatura |
| `POST /licenses/activate`, `/licenses/verify` | Ativar e verificar | Conta e PC |
| `GET /account/devices`, `POST`, `PATCH`, `DELETE` | Vincular, nomear e remover | Conta |
| `POST /devices/{id}/restore` | Restaurar a identidade | Prova da chave |
| `GET /free-policy`, `POST /free-usage` | Regras e contador do Free | PC |
| `GET /campaigns` | Anúncios válidos | PC |
| `POST /events` | Eventos de sessão | PC |
| `/admin/*` | Painel | Administrador com 2FA |
| `POST /devices`, `GET /device`, `/call`, `/answer` | Conexão por ID | **Já existem** |

Conteúdo assinado de `POST /licenses/verify`:

```json
{
  "userId": "u_123", "deviceId": "123456789012",
  "status": "active", "plan": "pro",
  "features": ["fileTransfer", "unattended"],
  "deviceLimit": 5, "devicesInUse": 2,
  "licenseExpiresAt": "2027-12-19T00:00:00Z",
  "issuedAt": "2026-12-19T12:00:00Z",
  "refreshAfterSeconds": 21600,
  "graceUntil": "2026-12-26T12:00:00Z"
}
```

Resposta de `GET /free-policy`:

```json
{ "version": 3, "intervalSeconds": 300,
  "pauseSeconds": [10, 20, 30, 50, 180, 360], "resetAfterIdleHours": 24 }
```

## 7. Etapas

Cada etapa termina com testes, revisão de segurança e uma versão utilizável.

| Etapa | Entrega | Depende de |
|---|---|---|
| 0. Base | Código no GitHub, teste entre dois PCs reais | Você |
| 1. Vídeo | H.264, vários monitores, retransmissor para redes restritas | Custo do retransmissor |
| 2. Acesso com senha | Senha, perfis, 2FA, IDs autorizados, histórico, nos dois formatos | Etapa 0 |
| 3. Instalado | Serviço, tela de login, UAC, Ctrl+Alt+Del, instalador, atualização, backup do ID | Certificado para distribuir |
| 4. Contas e licença | Cadastro, e-mail, sessões, licença assinada, painel básico | E-mail, plano pago do Workers |
| 5. Comercial | Planos, checkout, Free com interrupções, anúncios, painel completo | Provedor de pagamento, preços |
| 6. Recursos extras | Arquivos, áudio, microfone, impressão | Etapas 2 e 3 |
| 7. Lançamento | Teste de invasão, documentação, backup e recuperação | Termos revisados por advogado |

**Andamento (2026-12-22)**

| Etapa | Feito | Falta |
|---|---|---|
| 0 | Código no GitHub até a 0.14.0 | Commit do trabalho de contas, compra e licença; teste entre dois PCs em redes diferentes |
| 1 | H.264 pelo Media Foundation | Captura DXGI, vários monitores, retransmissor (TURN) |
| 2 | — | Senha de acesso (PAKE), perfis, 2FA, IDs autorizados, histórico |
| 3 | — | Serviço, instalador, atualização, backup do ID (precisa de certificado) |
| 4 | Cadastro, e-mail, sessões da página, licença assinada no aplicativo, painel administrativo básico (não publicado) | Publicar o painel e criar o administrador |
| 5 | Planos, compra pelo Mercado Pago, Free com pausas, anúncios | Painel completo, imagem nos anúncios, aviso por webhook, assinatura com renovação automática |
| 6 | — | Arquivos, áudio, microfone, impressão |
| 7 | — | Teste de invasão, termos, backup |

O portátil recebe as etapas 1, 2, 4, 5 e 6 ao mesmo tempo que o instalado. A impressão será feita enviando o documento para o PC de quem conecta, sem driver próprio.

## Pagamento com Mercado Pago

Conferido na documentação oficial em 2026-12-20.

| Forma | Produto do Mercado Pago | Renovação |
|---|---|---|
| Cartão de crédito ou saldo Mercado Pago | Assinaturas (`/preapproval`, checkout pelo `init_point`) | Automática |
| Pix, boleto ou cartão, por período (por exemplo, 12 meses) | Checkout Pro, pela API de Orders | Manual: o Deskfly avisa antes de vencer e gera nova cobrança |

- **Pix não serve para a assinatura automática.** Pix e boleto deixam de ser aceitos em Assinaturas depois de 15/03/2027, e o Pix Automático não é oferecido nesse produto. Por isso o Pix é vendido por período.
- No Brasil, o checkout de Assinaturas não oferece cartão de débito.

Preços para 1 dispositivo (o PC de quem conecta), em vigor desde 2026-12-22 (antes: R$ 69,00 e R$ 599,00):

| Período | Preço | Equivale por mês |
|---|---|---|
| Mensal | R$ 39,90 | R$ 39,90 |
| Anual | R$ 399,00 | R$ 33,25 |

O anual sai R$ 79,80 (16,7%) mais barato que 12 mensais. Os valores ficam no banco, em centavos, e mudam pelo painel.

A partir de 2 dispositivos há **3% de desconto sobre o total** (decidido em 2026-12-20). O total é calculado em centavos, no servidor, e arredondado uma só vez, no fim:

| Dispositivos | Mensal | Anual |
|---|---|---|
| 1 | R$ 39,90 | R$ 399,00 |
| 2 | R$ 77,41 | R$ 774,06 |
| 3 | R$ 116,11 | R$ 1.161,09 |
| 5 | R$ 193,52 | R$ 1.935,15 |

Não há período de teste: o Free cumpre esse papel.

Regras da integração:

1. O preço sai do nosso banco no momento da compra; nunca do aplicativo ou do anúncio.
2. O pedido leva um código nosso (`external_reference`) que liga o pagamento à conta e ao plano.
3. O aviso é aceito só com a assinatura `x-signature` (HMAC) válida. Depois, a API consulta o pagamento no Mercado Pago e confere valor, moeda, situação e código antes de ativar.
4. O Mercado Pago espera a resposta por 22 segundos e repete o aviso se não a receber. O mesmo evento é processado uma só vez (`payment_events`).
5. Uma verificação diária compara assinaturas e pagamentos, para o caso de um aviso se perder.
6. Reembolso e contestação suspendem a licença. Falha na renovação do cartão dá alguns dias de prazo antes de voltar ao Free.
7. O Access Token e a chave do webhook ficam só como segredos do servidor. Testes usam credenciais e usuários de teste.

Testado na conta de teste em 2026-12-20 (API de Orders, `POST /v1/orders`), sem código no servidor ainda:

- Criar, consultar, cancelar, pagar com cartão aprovado e reembolsar o total funcionaram.
- Repetir o envio com a mesma `X-Idempotency-Key` devolve o mesmo pedido. Total diferente da soma dos itens é recusado.
- **Pago é só `processed` com `accredited`.** Depois do reembolso, `total_paid_amount` continua com o valor cheio, então ele sozinho não prova que a licença está paga. O estado muda para `refunded`.
- Um segundo reembolso é recusado (`order_already_refunded`).
- Cartão recusado: o pagamento fica `failed` (`insufficient_amount`), mas o pedido fica `action_required` com `waiting_retry`, e não `failed`. O cliente pode tentar de novo no mesmo pedido. Esse detalhe não está na tabela de estados da documentação; estado desconhecido nunca libera licença.
- Falta testar: Pix, boleto, contestação, webhook e Assinaturas.

## Troca do nome

- O programa se chamou AJP Remote, depois DeskLume (2026-12-19) e agora **Deskfly** (2026-12-24, ADR 0012), um nome mais fácil de guardar.
- Muda o que o usuário vê: título, instalador, arquivo `Deskfly.exe`, textos, e-mails, página da conta, painel e endereço de download (`/deskfly.exe`; `/desklume.exe` e `/ajpremote.exe` continuam funcionando).
- Os dados das pastas `DeskLume` e `AJP Remote` são copiados para a nova, e o ID continua o mesmo. A inicialização com o Windows também é atualizada.
- Nomes internos que fazem parte da conexão e das assinaturas (como `ajp-remote-v1`, `desklume-app-v1` e `desklume-license`) ficam como estão, para versões antigas e novas continuarem conversando.
- Deskfly é só o nome do programa; a desenvolvedora é a AJP Tech. O endereço continua sendo `remote.ajptech.com.br`.

## 8. Decisões

| # | Pergunta | Recomendação |
|---|---|---|
| 1 | Nome: **Deskfly** (decidido em 2026-12-24; antes DeskLume). Qual domínio? | **Decidido (2026-12-20):** continua `remote.ajptech.com.br`. Verificar o nome no INPI antes do lançamento comercial |
| 2 | O Free exige conta? | **Decidido (2026-12-19):** não. Conta só para plano pago |
| 3 | O painel web pode usar o banco? | **Decidido (2026-12-19):** sim, sempre pela API, com 2FA e registro de tudo |
| 4 | Quem precisa de licença? | **Decidido (2026-12-19):** quem conecta. O login funciona só na quantidade de PCs comprada |
| 5 | "Ocultar a tela remota" pode existir? | Só no instalado, com senha, ligado pelo dono e com aviso visível. Sem isso, serve a golpes |
| 6 | Quais planos, preços, limites e período de teste? | **Preço para 1 dispositivo (2026-12-22):** R$ 39,90 por mês ou R$ 399,00 por ano. A partir de 2 dispositivos, 3% de desconto no total. Sem período de teste: o Free cumpre esse papel |
| 7 | Qual provedor de pagamento? | **Escolhido (2026-12-20):** Mercado Pago. Conferir as taxas da conta antes de definir preços |
| 8 | O Free vale também na rede local sem internet? | Sim, com as últimas regras recebidas |
| 9 | Por quantos dias vale a tolerância sem internet? | 7 |
| 10 | Aprova os gastos? | Workers pago, retransmissor, e-mail, certificado, domínio. Levantar os valores antes de contratar |

## Segurança

**Já existe:** chave por PC, criptografia mútua com chave conferida, consentimento por sessão, permissões verificadas em cada comando, túnel que o servidor não lê, limites de tentativas e dados locais criptografados.

**Será incluído:** Argon2id, tokens renováveis, PAKE, bloqueio progressivo, 2FA, licença e atualização assinadas, auditoria só de inclusão, serviço com comunicação local restrita e testes de abuso.

**Maiores riscos:** golpe do falso suporte; o serviço, que roda com poder total no PC; e o canal de atualização, que se for invadido atinge todos os clientes. Os dois últimos recebem revisão própria antes de publicar.
