# ADR 0006: ID fixo e início com o Windows

- **Status:** aceito (pedido do responsável pelo produto)
- **Data:** 2026-12-19
- **Altera:** a regra "sem inicialização automática" e a persistência desligada por padrão

## Decisão

1. O ID é mantido desde a primeira abertura. A chave fica em `%LOCALAPPDATA%\AJP Remote\profile.dat`, criptografada com DPAPI para o usuário do Windows. Não há opção para desligar (decisão do responsável). Para apagar os dados de um PC, feche o programa e exclua essa pasta. O servidor nunca libera um ID fixo.
2. "Iniciar com o Windows" vem **desligado**. Ao ligar, o aplicativo copia a si mesmo para `%LOCALAPPDATA%\Programs\AJP Remote` e cria uma entrada em `HKCU\...\Run`, visível no Gerenciador de Tarefas. Não usa serviço nem privilégio de administrador.
3. O ícone ao lado do relógio aparece sempre que o aplicativo está aberto. Com o início automático ligado, fechar a janela a esconde; "Sair", no ícone, encerra a presença. Com ele desligado, fechar encerra tudo, como antes.
4. Só uma cópia roda por usuário. Abrir de novo mostra a janela existente.

## Segurança

- Nada muda no consentimento: cada sessão ainda precisa ser aceita no PC acessado.
- Como em qualquer instalador, a cópia instalada é um arquivo novo, sem a marca de download. A avaliação do SmartScreen ocorre quando o usuário abre o arquivo baixado.

## Limites

- O aplicativo só abre depois que o usuário entra no Windows. Na tela de login, após reiniciar, o PC não fica acessível. Isso exigiria um serviço instalado por um administrador, fora do escopo atual.
- Um PC suspenso ou desligado não fica acessível.
- Acesso sem ninguém para aceitar depende do acesso com senha, ainda pendente (ADR 0005).
- Para atualizar: "Sair" no ícone e abrir o programa novo, que substitui a cópia instalada.
