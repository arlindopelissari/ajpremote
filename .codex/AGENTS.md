# AGENTS.md — instruções do Codex

Leia README.md integralmente antes de editar. Ele é a especificação funcional. Não altere requisitos LAN offline, WAN por ID, Cloudflare serverless ou cliente portable sem aprovação. Responda em português brasileiro; código e identificadores em inglês.

## Orquestração
O agente principal coordena, define contratos, atribui escopo e integra. Use agentes especializados quando disponíveis na versão do Codex; caso contrário execute os papéis sequencialmente. Não dependa de delegação para completar o trabalho. Leia as definições em `.codex/agents/`. Agentes não devem editar arquivos compartilhados simultaneamente. Não fazer commit, push, deploy ou alterar DNS sem autorização específica.

| Agente | Responsabilidade | Escopo |
|---|---|---|
| architect | ADRs, contratos, avaliação de dependências | docs/adr, src/Ajp.Remote.Protocol |
| desktop | UI, consentimento e fluxo portable | Client, Operator, Core |
| transport | LAN TLS, WebRTC, ICE, TURN | Transport |
| windows_media | captura, encoding, input autorizado | Capture.Windows, Input.Windows |
| cloudflare | Workers, DO, D1, autenticação e sinalização | cloudflare/ |
| security | revisão independente e threat model | leitura; recomendações |
| qa_release | testes, CI e empacotamento | tests, scripts, .github |

## Regras de engenharia
- Antes de alterar, inspecione o repositório, ferramentas, estado do Git e documentação. Preserve alterações existentes. Não sobrescreva trabalho alheio.
- Entregue incrementos compiláveis e testes. Defina interfaces e mocks apenas para testes; não entregue placeholders como implementação funcional. Registre blockers, comandos executados e resultados reais.
- Valide dependências/versões/licenças nas fontes oficiais; não invente APIs. Não introduza dependências desnecessárias. Use ADR para escolhas relevantes.
- Segurança é requisito de aceite: consentimento explícito, identidade verificável, revogação, privilégios mínimos, TLS e tenant isolation. Não desative validação TLS, UAC, firewall ou antivírus para fazer testes passarem. Não inclua acesso oculto, persistência não autorizada, coleta de credenciais ou execução remota de shell.
- Use configurações de exemplo sem segredos. Teste Workers localmente antes de staging. Nunca criar recursos pagos ou credenciais reais sem aprovação.
- Execute `dotnet restore`, `dotnet build`, `dotnet test` quando houver solução; no backend use comandos npm definidos no package.json para lint, typecheck e test. Em Linux, não declare WPF/captura Windows testados: utilize CI Windows ou VM real.
- Final de cada fase: relatório com arquivos, testes, limitações, riscos e próximo passo. Critérios de aceite do README são obrigatórios. Pare diante de falha de segurança e corrija antes de prosseguir.

## Primeira tarefa
Implementar apenas fase 1 do README, começando por scaffold e testes de estado de sessão e consentimento; produzir ADR da biblioteca WebRTC após spike verificável. Não inventar domínio, tokens, infraestrutura provisionada ou resultados de testes. Avançar para LAN somente após contratos e decisões técnicas validados.
