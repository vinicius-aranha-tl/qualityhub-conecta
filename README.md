# Quality Hub

Plataforma interna que centraliza as métricas de automação de testes (API e UI) de vários projetos.

## Arquitetura
- TanStack Start (React + TypeScript), Recharts, Tailwind.
- Backend .NET com autenticação de um administrador e MongoDB para projetos e configurações dos gráficos.
- `src/lib/metrics.ts` — regras de negócio puras (taxa de sucesso, dedup de reruns, flaky, cobertura, projeção).
- `src/lib/normalize.ts` — leitura e normalização dos arquivos `quality-hub/*.json`.
- `src/lib/sources.functions.ts` — leitura das execuções recebidas no MongoDB, do histórico legado e da cobertura de contrato no GitHub. O token de leitura do GitHub permanece no servidor.

## Variáveis de ambiente (servidor)
- `GITHUB_TOKEN` — Fine-grained token, permissão Contents: Read-only somente nos repositórios de automação.
- `BACKEND_URL` — endereço interno do backend para as funções do servidor; por padrão `http://127.0.0.1:5080` no desenvolvimento.

## Rodar localmente
```
bun install
bun run dev
```
O backend deve estar em execução e o administrador deve estar configurado. Consulte `backend/README.md`.
Testes: `bunx vitest run`.

## Configurar o GitHub
1. Crie o token de leitura e salve como `GITHUB_TOKEN` nos segredos do projeto.
2. Em Projetos → projeto → Fontes do GitHub, informe organização, repositório e branch (padrão `automation-metrics`) de API e UI.
3. Use "Testar conexão" para ver o status de cada arquivo em `quality-hub/`.

Sem repositório configurado, o painel informa que a fonte está indisponível.

## Receber execuções do GitHub Actions

1. Implante o backend e o frontend com o suporte à ingestão.
2. Em Projetos, cadastre o proprietário e repositório de cada frente de API ou UI.
3. Nos repositórios de teste, configure a variável de Actions `QUALITY_HUB_URL` com a URL HTTPS base do backend .NET.
4. Integre os workflows de envio à `main`. Na rodada agendada (agendamento do GitHub ou disparo do Jenkins), o job envia `latest.json` para `POST /api/v1/ci/metrics`, usando a identidade OIDC emitida pelo GitHub.

A API vincula a identidade ao repositório registrado, ao workflow da `main`, ao evento (`schedule` ou `workflow_dispatch`) e ao ID e à tentativa da execução. Reenviar a mesma execução e tentativa atualiza o registro no MongoDB. O painel combina as execuções recebidas com o histórico legado sem duplicá-las. A cobertura de contrato continua na sua fonte GitHub.

## Configurar o Azure DevOps (bugs)
1. No Azure DevOps, crie um Personal Access Token com escopo **Work Items: Read** na organização e salve como `AZURE_DEVOPS_PAT` nos segredos do projeto (localmente, em `.env.local`). Reinicie o servidor.
2. Em Bugs → "Configurar Azure DevOps" (administrador), informe organização, projeto, área raiz (cada subárea é uma squad) e o time do quadro. É uma configuração só para todos os projetos.
3. Clique em "Atualizar dados": o servidor lê o Azure e salva a leitura no MongoDB. Os demais usuários veem essa leitura.

## Adicionar uma nova fonte de métricas
1. Adicione o arquivo em `QUALITY_HUB_FILES` (`src/lib/normalize.ts`).
2. Crie um normalizador puro com teste em `normalize.test.ts`.
3. Use-o em `loadDashboardData` e exponha o dado nos widgets.
