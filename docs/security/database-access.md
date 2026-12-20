# Acesso ao banco D1

Data: 2026-12-18. Regra definida pelo responsável pelo produto.

## Regra

O banco só pode ser acessado pelo aplicativo AJP Remote. A única exceção é a máquina de desenvolvimento.

## Como se aplica

- **Aplicativo:** nunca acessa o D1 diretamente. Ele chama o Worker, que exige a prova de posse da chave do ID (ADR 0005) e consulta o banco pelo binding `DB`. Nenhuma credencial da Cloudflare ou do banco vai no executável.
- **Worker:** não deve existir rota de SQL livre, exportação ou administração do banco. `workers_dev` e `preview_urls` ficam desligados.
- **Outros Workers e projetos:** não podem ter binding para bancos `ajp-remote-*`.
- **Desenvolvimento:** acesso remoto só pelo Wrangler autenticado nesta máquina. Testes usam banco local.
- **CI:** não recebe token da Cloudflare com permissão de D1.

## Limite conhecido

O D1 não tem endpoint público nem senha de conexão, mas quem controla a conta Cloudflare (painel, API ou Wrangler) sempre pode ler e alterar o banco. O D1 não oferece restrição por máquina para esse acesso. A proteção depende da conta: MFA, nenhum membro desnecessário e nenhum token de API com permissão de D1 sem uso.
