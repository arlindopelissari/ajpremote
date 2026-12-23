# ADR 0008: contas de cliente e página "Minha conta"

- **Status:** aceito no código, revisado por um revisor de segurança independente em 2026-12-21. Ainda não publicado.
- **Data:** 2026-12-21

## Contexto

O responsável pelo produto pediu uma página em que o cliente entra com e-mail e senha para ver a assinatura. O plano (etapa 4) prevê cadastro, confirmação por e-mail e login. O Free continua sem conta (ADR 0005, decisão 2 do plano). O banco só é acessado pelo Worker (decisão 3).

## Decisão

1. **Página em `remote.ajptech.com.br/conta`**, servida pelo próprio Worker:
   - HTML, CSS e JavaScript fixos, com política de conteúdo restrita (`script-src 'self'`, `frame-ancestors 'none'`);
   - o script só escreve texto na tela (`textContent`), nunca HTML.
2. **API em `/v1/account/*`:** `register`, `verify`, `login`, `logout`, `me`, `forgot`, `reset`.
3. **Senhas:**
   - PBKDF2-SHA-256 com 100.000 iterações e sal por senha;
   - antes do PBKDF2, a senha passa por HMAC com um segredo do Worker (`PASSWORD_PEPPER`), que não fica no banco;
   - o formato gravado traz o algoritmo e as iterações, para trocar de método no próximo login sem pedir senha nova.
   - **Desvio do plano:** o plano previa Argon2id. O Workers não oferece Argon2 nativo; em WASM, ele estoura o limite de CPU por pedido. 100.000 iterações é o máximo que o Workers aceita no PBKDF2. O segredo fora do banco compensa a diferença: uma cópia do banco sozinha não basta para testar senhas.
4. **Sessão no navegador:**
   - cookie `__Host-dl_session` com 32 bytes aleatórios, `HttpOnly`, `Secure` e `SameSite=Strict`;
   - o banco guarda só o SHA-256 do cookie;
   - a sessão vence após 24 horas sem uso ou 7 dias no total;
   - trocar a senha encerra todas as sessões.
5. **Proteção contra pedidos de outros sites:** todo POST exige o cabeçalho `Origin` igual ao do próprio site, além do `SameSite=Strict`.
6. **Não revelar quem tem conta:**
   - cadastro e "esqueci a senha" dão a mesma resposta, exista o e-mail ou não;
   - quem já tem conta recebe um e-mail avisando da tentativa;
   - login com e-mail desconhecido faz o mesmo cálculo de senha que um real;
   - os e-mails saem depois da resposta (`waitUntil`).
7. **Códigos por e-mail:**
   - 32 bytes aleatórios, valem uma vez;
   - 24 horas para confirmar o e-mail e 1 hora para escolher uma nova senha;
   - o banco guarda só o SHA-256;
   - o código vai depois do `#` no endereço, parte que o navegador nunca envia a servidor nenhum; a página o apaga da barra assim que lê.
8. **Limites:** 20 pedidos por minuto por endereço de rede e 5 por minuto por e-mail. O segundo vale igual para e-mails com e sem conta.
9. **E-mail:** conta SMTP da empresa, sempre com TLS (STARTTLS na 587), por `cloudflare:sockets`. As credenciais são segredos do Worker e não vão para o repositório.
10. **Registro de eventos:**
    - tabela `customer_audit`, só de inclusão: gatilhos impedem alterar e, por 1 ano, apagar;
    - guarda a ação, o resultado, a hora e só a rede do endereço (IPv4 /24, IPv6 /48), por minimização de dados (LGPD).
11. **Assinatura:** a tabela `subscriptions` será preenchida pelo pagamento (Mercado Pago, próximo passo). A página só lê. Sem assinatura, mostra "Free".

## Correções da revisão de segurança

1. **Sequestro de conta não confirmada:**
   - num cadastro repetido, enquanto ninguém confirmou o e-mail, vale o último: nome e senha são trocados e os links antigos param de funcionar;
   - "Esqueci a senha" também confirma o e-mail;
   - os e-mails não levam o nome digitado, que pode ser de quem não é dono da caixa.
2. **Tempo de resposta:**
   - cadastro e "esqueci a senha" fazem as gravações e o envio depois de responder;
   - o cadastro calcula o hash da senha sempre, use-o ou não;
   - as falhas de login são gravadas depois da resposta.
3. **Força bruta e excesso de e-mails:**
   - depois de 5 senhas erradas seguidas, a conta espera 15 minutos, depois 30, 60, até 1 dia. Login certo ou senha nova zeram a contagem;
   - no máximo 1 e-mail de cada tipo a cada 10 minutos por endereço;
   - o limite por rede usa o bloco /64 no IPv6.
4. **Outras correções:**
   - aviso por e-mail quando a senha é trocada;
   - o formato da senha guarda a versão do segredo (`p1`), para permitir a troca do segredo no futuro;
   - "nova senha" não vale para conta desativada;
   - o envio de e-mail fecha a conexão ao estourar o tempo.
5. **Guarda do registro de eventos:** 1 ano. Antes disso, um gatilho impede apagar; depois, a limpeza diária remove.

**Riscos que continuam:**
- Uma conta bloqueada responde "muitas tentativas", o que indica que ela existe. Só aparece depois de 5 erros nessa conta.
- PBKDF2 com 100.000 iterações fica abaixo das 600.000 recomendadas pela OWASP. O segredo fora do banco compensa; se o plano pago do Workers for aprovado, reavaliar Argon2id.

## Consequências

- **Custo de CPU:** cada login, cadastro e troca de senha gasta cerca de 15 ms de CPU com o PBKDF2 (medido pelo revisor no Node). O plano gratuito do Workers permite 10 ms por pedido, então esses pedidos podem ser recusados (erro 1102). Medir em produção; se falhar, é preciso o plano pago, de US$ 5 por mês (decisão 10 do plano).
- **Não incluído:** 2FA para clientes (o plano exige 2FA só no painel administrativo); excluir a conta pela página; trocar o e-mail.
- **Pendências para produção:** criar o segredo `PASSWORD_PEPPER`, gravar os segredos de SMTP no Worker e aplicar as migrações `0003` e `0004` no banco de produção.
