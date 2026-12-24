# ADR 0011: painel administrativo

- **Status:** aceito no código e testado com o servidor simulado. Ainda não publicado.
- **Data:** 2026-12-22

## Contexto

Até aqui, toda mudança de licença, preço ou anúncio foi feita direto no banco de produção, por comando. Isso é lento e arriscado, e não deixa registro do que mudou. O plano (etapas 4 e 5) pede um painel com verificação em duas etapas e registro de tudo. A decisão 3 diz que o painel acessa o banco **sempre pela API**.

## Decisão

1. **Endereço `/admin`, no mesmo Worker.**
   - É uma página estática com a mesma política de segurança da `/conta`: sem script em linha, e o script só escreve texto na tela, nunca HTML.
   - Não usa React, ao contrário do que o plano previa, para não trazer dependências novas nem um segundo projeto para manter.
   - A página não aparece em buscadores (`noindex`).
2. **Quem é administrador.**
   - É uma conta de cliente listada na tabela `admins`.
   - Só a empresa acrescenta administradores, por comando no banco; o painel não cria administradores.
3. **Entrada em duas etapas, sempre.**
   - **1ª etapa:** e-mail e senha, com os mesmos limites e bloqueios da `/conta`.
   - **2ª etapa:** código de 6 dígitos de um app autenticador (TOTP, RFC 6238).
   - Cada código vale uma única vez.
   - Depois de 5 códigos errados, a entrada fica bloqueada por 15 minutos. Cada novo bloqueio seguido dura o dobro do anterior, até 1 dia; um código certo zera a contagem.
   - Quando o bloqueio acontece, o dono da conta recebe um e-mail de alerta: a senha estava certa, então alguém pode tê-la.
   - Quem não é administrador recebe a mesma resposta de uma senha errada.
4. **Configuração da 2ª etapa.**
   - Na primeira entrada, o servidor envia ao e-mail da conta um endereço válido por 1 hora.
   - Enquanto esse endereço vale, entrar de novo com a senha não gera outro. Assim, quem só tem a senha não atrapalha uma configuração em andamento.
   - Esse endereço mostra um QR code para o app autenticador ler (e, se preciso, a chave para digitar) e confirma com um código. O QR code é gerado pelo próprio servidor (`cloudflare/src/qr.ts`), sem biblioteca nova nem serviço externo, para a chave não sair do site; a página só desenha os quadrados.
   - A chave fica cifrada (AES-GCM) com uma chave derivada do segredo `PASSWORD_PEPPER`, então uma cópia do banco sozinha não a revela. A cifra fica presa à conta: copiada para a linha de outro administrador, ela não abre.
5. **Sessão do painel.**
   - Cookie próprio (`__Host-dl_admin`, HttpOnly, Secure, SameSite=Strict).
   - Termina após 30 minutos sem uso e dura no máximo 8 horas.
   - Toda mudança exige que o pedido venha do próprio site.
6. **Registro.**
   - Cada ação vai para `admin_audit`, com os valores de antes e de depois, quem fez e a rede.
   - O registro é gravado na mesma transação da mudança. Uma mudança que não aconteceu não é registrada.
   - Também são registrados: entradas (certas, erradas, bloqueadas e código repetido), saída, abertura do endereço de configuração e cada cliente consultado.
   - Gatilhos do banco impedem alterar ou apagar esse registro.

## O que o painel faz

| Seção | Ações |
|---|---|
| Visão geral | Contas, assinaturas ativas, vagas em uso, vendas e pagamentos em 30 dias, PCs ativos em 7 dias |
| Clientes | Buscar; ver assinatura, PCs com vaga, compras e eventos; dar ou mudar assinatura (cortesia); cancelar; liberar vaga; desativar e reativar a conta |
| Preços | Mensal e anual, em reais; valem para as próximas compras |
| Plano Free | Intervalo entre pausas, durações e quando a sequência recomeça; o aplicativo lê a nova regra ao abrir |
| Anúncios | Criar e editar: título, texto, botão para uma página `https` de `ajptech.com.br`, datas, prioridade e ativo |
| Registro | Últimas 100 ações |

Regras de cada ação:
- **Desativar uma conta:** encerra as sessões dela na página e no aplicativo. A conta de um administrador, inclusive a própria, não muda pelo painel.
- **Liberar uma vaga pelo painel:** não conta no limite de trocas do cliente.
- **Diminuir o número de PCs:** as vagas que sobram são liberadas na hora, a começar pelos PCs vistos há mais tempo. Cancelar a assinatura libera todas.
- **Dar assinatura:** se o cliente já tiver uma ativa (dois cliques ao mesmo tempo, por exemplo), o pedido é recusado em vez de criar uma segunda.
- **Anúncios:** o endereço do botão não pode ter espaços nem caracteres de controle e é gravado já normalizado. Título e botão ficam em uma linha. Nenhum texto aceita caracteres que invertem a ordem da escrita.
- **Troca de senha pela recuperação:** encerra também a sessão do painel.

## Correções da revisão de segurança

Uma revisão independente não achou falha grave, mas apontou pontos que foram corrigidos e testados:
- contagem de códigos errados num único comando do banco, para que tentativas simultâneas não escapem dela, e bloqueio progressivo com alerta por e-mail;
- endereço de configuração mantido enquanto vale, e confirmação presa à chave conferida;
- registro na mesma transação da mudança, com as ações de entrada, saída e consulta;
- vagas liberadas ao diminuir PCs ou cancelar; assinatura duplicada recusada;
- versão da regra do Free calculada pelo banco;
- validação mais rígida dos anúncios;
- chave da 2ª etapa presa à conta; chave ilegível fecha o painel e fica registrada;
- contas de administrador protegidas contra desativação pelo painel;
- limite de pedidos também nas consultas; a hora de uso da sessão é gravada no máximo uma vez por minuto.

## Consequências e riscos

- **Um único papel.** Por enquanto existe só o papel `owner`, com acesso a tudo.
- **E-mail da conta.** Quem controla o e-mail e a senha da conta de um administrador sem 2ª etapa pode configurá-la. Por isso, a 2ª etapa deve ser configurada logo depois de criar o administrador.
- **Perda do celular.** Um administrador que perder o app autenticador volta a configurar a 2ª etapa por comando no banco: o comando apaga a chave, e na próxima entrada chega um novo endereço por e-mail.
- **Troca do segredo de senha.** Trocar o `PASSWORD_PEPPER` invalida as senhas e as chaves da 2ª etapa.

## Testes

`cloudflare/test/admin.test.ts`, 10 testes:
- configuração da 2ª etapa e uso único do endereço;
- endereço de configuração mantido enquanto vale, com um único e-mail;
- código usado uma única vez; um código certo zera a contagem de bloqueios;
- quem não é administrador recebe resposta igual à de senha errada;
- bloqueio após códigos errados, registro da tentativa bloqueada, alerta por e-mail e segundo bloqueio com o dobro do tempo;
- troca de senha pela recuperação encerrando a sessão do painel;
- recusa de pedidos de outro site;
- assinatura dada pelo painel, consulta registrada, conta desativada, recusa de desativar um administrador e registro com antes e depois, que não pode ser alterado nem apagado;
- vagas liberadas ao diminuir PCs (fica o PC visto por último) e ao cancelar, sem assinatura duplicada;
- preços, regra do Free com versão que sobe a cada mudança e anúncios, recusando endereço com espaço, título com quebra de linha e caractere de inversão;
- página servida com a política de segurança.

Total do servidor: 77 de 77, rodado duas vezes. Typecheck e lint sem erros.

**Não testado:** o painel publicado, com um administrador e um app autenticador reais; o envio real de e-mail.
