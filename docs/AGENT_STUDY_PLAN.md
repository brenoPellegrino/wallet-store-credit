# Guia de estudo: agente de IA no wallet-store-credit

15/12/2026

## Veredito: estude o Microsoft Agent Framework

Para um projeto novo, o Microsoft Agent Framework vale mais a pena. Ele chegou à versão 1.0 estável em abril de 2026 para .NET e Python, e a Microsoft o apresenta como sucessor do Semantic Kernel e do AutoGen para agentes ([Visual Studio Magazine](https://visualstudiomagazine.com/articles/2026/04/06/microsoft-ships-production-ready-agent-framework-1-0-for-net-and-python.aspx)).

O Semantic Kernel continua ativo e recebendo releases, mas a documentação oficial agora é um guia de migração dele para o Agent Framework ([Microsoft Learn](https://learn.microsoft.com/en-us/agent-framework/migration-guide/from-semantic-kernel)). Estudar o SK hoje é aprender a API que o mercado está deixando.

| | Microsoft Agent Framework | Semantic Kernel |
| --- | --- | --- |
| Status | 1.0 estável (abr/2026), foco de novos recursos | Ativo, em transição para o Agent Framework |
| Namespace | `Microsoft.Agents.AI` + `Microsoft.Extensions.AI` | `Microsoft.SemanticKernel` |
| Como define uma ferramenta | Método comum + `[Description]`, registrado com `AIFunctionFactory.Create` | `[KernelFunction]` + plugin + `Kernel` |
| Como cria o agente | `chatClient.AsAIAgent(...)` | `ChatCompletionAgent` com `Kernel` |
| Conversa | `agent.CreateSessionAsync()` | Thread criada por você, específica do provedor |
| Fluxos em grafo | Workflows (equivalente ao LangGraph) | Process Framework, menos usado |
| Provedores | OpenAI, Azure OpenAI, Anthropic, Gemini, Bedrock, Ollama, Foundry | OpenAI, Azure OpenAI e conectores da comunidade |

O Semantic Kernel só vale a pena se você for trabalhar num sistema que já usa ele. Nesse caso, os conceitos são os mesmos e a migração é guiada.

Para o seu LinkedIn, "agente com Microsoft Agent Framework 1.0" também é a palavra-chave mais atual.

## Conceitos que você precisa dominar

São cinco ideias. Cada etapa do plano abaixo pratica uma delas.

- **Chat client (`IChatClient`)**: a conexão com o modelo (OpenAI, Anthropic, Ollama). Vem do `Microsoft.Extensions.AI` e é a base de tudo.
- **Agente (`AIAgent`)**: o chat client mais instruções de sistema e uma lista de ferramentas. Ele roda o loop de "pensar, chamar ferramenta, pensar de novo" para você.
- **Ferramenta (function tool)**: um método C# comum com `[Description]`. O modelo lê a descrição e decide quando chamar. Quem executa é o seu código, nunca o modelo.
- **Sessão (`AgentSession`)**: guarda o histórico da conversa, para que "e o extrato?" depois de "qual meu saldo?" faça sentido.
- **Aprovação humana (human-in-the-loop)**: uma ferramenta marcada como "exige aprovação" faz o agente parar e devolver um pedido de confirmação em vez de executar. Você só continua depois que o usuário aprova ([Microsoft Learn: tool approval](https://learn.microsoft.com/en-us/agent-framework/agents/tools/tool-approval)).
- **Workflow**: um grafo de etapas com estado, o equivalente ao LangGraph. Só vale a pena quando o fluxo tem caminhos fixos que você quer controlar, como roteamento ou validação antes do agente.

## Arquitetura: um projeto novo em cima da API que já existe

O agente vira um projeto novo, `src/Wallet.Agent`, que chama a `Wallet.Api` por HTTP. Ledger, idempotência e concorrência continuam onde estão. Cada ferramenta do agente é um método C# que chama um endpoint existente.

```mermaid
flowchart LR
    U[Usuário<br/>chat ou API] <--> A
    subgraph AG[Wallet.Agent - novo projeto]
        A[AIAgent + sessão] --> T1[Consultar saldo<br/>GET /wallets/:id/balances]
        A --> T2[Ver extrato<br/>GET /wallets/:id/statement]
        A --> T3[Transferir - exige aprovação<br/>POST /transfers com EventId]
    end
    A <--> M[Modelo de IA<br/>OpenAI, Anthropic ou Ollama]
    T1 --> API[Wallet.Api - já existe<br/>valida, idempotência, transação]
    T2 --> API
    T3 --> API
    API <--> DB[(SQL Server - ledger)]
    style T3 stroke:#1f6feb,stroke-width:2px
```

O modelo só escolhe a ferramenta e os argumentos. Leituras rodam direto; a transferência para e espera o "sim" do usuário antes de chamar a API.

## Plano de estudo em 6 etapas

Cada etapa termina com algo rodando no wallet. Dá para fazer uma etapa por sessão de estudo e ter um commit para cada uma.

- [x] **1. Hello agent (console).** Crie `src/Wallet.Agent`, instale `Microsoft.Agents.AI` e o conector do seu provedor, e faça um agente responder no terminal. Comece com Ollama para não pagar API. *Aprende:* `IChatClient`, `AsAIAgent`, `RunAsync`.
- [x] **2. Primeira ferramenta: consultar saldo.** Crie um `WalletApiClient` (HttpClient tipado) e um método `GetBalances(walletId)` com `[Description]`, que chama `GET /wallets/{id}/balances`. Pergunte "quanto tenho?" e veja o agente decidir chamar. *Aprende:* `AIFunctionFactory.Create`, como a descrição guia o modelo.
- [x] **3. Extrato e conversa com memória.** Adicione `GetStatement` (`GET /wallets/{id}/statement`) e use uma `AgentSession` para que "e o extrato?" funcione depois do saldo. *Aprende:* sessões e como o modelo escolhe entre duas ferramentas.
- [ ] **4. Transferência com confirmação.** Adicione `Transfer(destino, valor, moeda)` chamando `POST /transfers`, embrulhado em `ApprovalRequiredAIFunction`. Quando vier um `ToolApprovalRequestContent`, mostre "Confirmar envio de 50 USD para X? (s/n)" e responda com `CreateResponse(true/false)`. *Aprende:* human-in-the-loop, a parte mais importante do projeto.
- [ ] **5. Expor como API.** Crie um endpoint `POST /agent/chat` (ou um chat simples no navegador) com a sessão por usuário. *Aprende:* agente dentro do ASP.NET Core, injeção de dependência, streaming com `RunStreamingAsync`.
- [ ] **6. Testes e observabilidade.** Teste as ferramentas sem o modelo (são métodos comuns), teste que a transferência nunca roda sem aprovação, e ligue logs ou OpenTelemetry nas chamadas de ferramenta. *Aprende:* middleware e como provar que o agente é seguro, que é o que rende no post.

Depois disso, se quiser ir além: um Workflow que valida o pedido antes do agente (limite diário, carteira de destino existe) ou expor as ferramentas como servidor MCP para o Claude Desktop usar sua carteira.

## Regras de segurança para dinheiro

A regra central: a IA propõe, o código valida, o usuário confirma. O modelo nunca move dinheiro sozinho.

- **Carteira de origem vem da sessão, não do modelo.** A ferramenta `Transfer` não recebe `sourceWalletId` como parâmetro. Ela pega a carteira do usuário logado. Assim, um prompt malicioso não consegue tirar dinheiro de outra carteira.
- **Idempotência já existe, use direito.** O `POST /transfers` já usa `EventId` como chave. Gere o `EventId` quando o pedido de aprovação é criado e reutilize o mesmo na execução. Se o usuário clicar "confirmar" duas vezes, a API devolve `Replayed = true` em vez de transferir de novo.
- **Valores validados no código.** Valor máximo por transferência, moeda permitida e carteira de destino existente são checados no C# antes de chamar a API, não confiados ao modelo.
- **Confirmação mostra os dados reais.** A mensagem de aprovação é montada a partir dos argumentos da chamada (`FunctionCallContent`), e não do texto que o modelo escreveu.
- **Ferramentas de leitura e escrita separadas.** Saldo e extrato rodam direto. Transferência, débito e crédito sempre com `ApprovalRequiredAIFunction`. Crédito e débito podem nem ser expostos ao agente.
- **Erros da API viram mensagens claras.** O 409 de saldo insuficiente e o 404 de carteira inexistente devem voltar para o modelo como texto simples, para ele explicar ao usuário sem inventar.

## Fontes

- [Microsoft Learn: aprovação de ferramentas (tool approval)](https://learn.microsoft.com/en-us/agent-framework/agents/tools/tool-approval), base da etapa 4
- [Microsoft Learn: migrar do Semantic Kernel para o Agent Framework](https://learn.microsoft.com/en-us/agent-framework/migration-guide/from-semantic-kernel), com a comparação lado a lado das APIs
- [Visual Studio Magazine: Agent Framework 1.0 para .NET e Python](https://visualstudiomagazine.com/articles/2026/04/06/microsoft-ships-production-ready-agent-framework-1-0-for-net-and-python.aspx), o que é estável e o que ainda está em preview
- [The .NET Insider #39](https://dotnet.news/p/the-net-insider-issue-39), com os exemplos de A2A e de respostas tipadas com `Microsoft.Extensions.AI`
