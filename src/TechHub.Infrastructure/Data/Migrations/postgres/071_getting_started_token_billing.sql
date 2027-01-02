-- ============================================================
-- 071: Replace premium requests with token-based billing in the getting started guide (issue #671)
-- Copilot bills tokens in GitHub AI Credits (1 credit = $0.01 USD), see migration 060 for the plans.
-- Also brings the chat modes of step 3 up to date with VS Code, where Plan moved to a mode picker next to the permissions.
-- Sources: https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/billing,
-- https://docs.github.com/en/copilot/reference/copilot-billing/models-and-pricing,
-- https://docs.github.com/en/copilot/reference/ai-models/supported-models,
-- https://code.visualstudio.com/docs/agents/run/approvals and https://code.visualstudio.com/docs/agents/run/planning
-- Only text that still describes the old situation is replaced, so edits made in the admin are kept.
-- ============================================================

UPDATE custom_page_data
SET json_data = jsonb_pretty(jsonb_set(
        json_data::jsonb,
        '{sections}',
        (
            SELECT jsonb_agg(
                CASE
                    WHEN s.section->>'title' = 'Step 1: Getting a GitHub Copilot License' THEN jsonb_set(
                        s.section,
                        '{content}',
                        to_jsonb(replace(replace(replace(
                            s.section->>'content',
                            'It includes a limited number of completions and chat messages per month,',
                            'Each month it includes 2,000 code completions and a limited allowance of GitHub AI Credits for chat and agents,'),
                            'If you need unlimited usage or enterprise features, GitHub offers several paid tiers:',
                            'If you need more usage or organization features, GitHub offers several paid plans. Each includes unlimited code completions and a monthly allowance of GitHub AI Credits (explained in step 4):'),
                            '- **Pro** - Unlimited completions and chat for individual developers',
                            $plans$- **Pro** ($10 USD per month) - 1,500 AI credits per month for individual developers
- **Pro+** ($39 USD per month) - 7,000 AI credits per month and access to more powerful models
- **Max** ($100 USD per month) - 20,000 AI credits per month$plans$)))
                    WHEN s.section->>'title' = 'Step 3: Choosing the Chat Mode'
                         AND s.section->>'content' LIKE '%modes-picker.png%' THEN s.section || jsonb_build_object(
                        'content', $step3$GitHub Copilot in VS Code lets you choose which **agent** you talk to, which **mode** it works in and what it may do without asking. You set these with the pickers in the chat input.

### Agents

![Agent picker in VS Code](/images/github-copilot/agents.png)

- **Agent** - Reads your code, edits files and runs terminal commands and MCP tools to complete a task. Use it for most hands-on development work.
- **Ask** - Answers questions and explains code without changing your files. Use it to understand code, an error message or a library, or to explore design options.

Below these you may see **custom agents**. They come with extensions and plugins, or your team defines them for recurring roles such as code review.

### Modes

![Mode and permission picker in VS Code](/images/github-copilot/modes-and-permissions.png)

- **Interactive** - You work with the agent step by step. Start here.
- **Plan** - The agent researches your project, asks questions and writes a plan for you to review before it changes code. Use it for large or uncertain changes. You can also type `/plan`.
- **Autopilot** - The agent keeps working without waiting for your next prompt, until it considers the task done.

### Permissions

Permissions decide when the agent asks before it acts:

- **Manual permissions** (default) - You review actions that aren't already approved.
- **Assisted permissions** - A model assesses each action and asks you about those that need review. It can make mistakes.
- **Allow all** - Tools run without asking, including ones that delete things. Only use this in a workspace you trust.

Autopilot is a mode, not a permission level: it keeps the agent working, while your permissions still decide what it may do. The **Sandbox** switch limits which files and network destinations commands can reach.

### Which Should I Use?

| Situation | Agent and mode |
|---|---|
| "How does this function work?" | Ask |
| "What does this error mean?" | Ask |
| "Add input validation to this form" | Agent, Interactive |
| "Write tests for the user service" | Agent, Interactive |
| "Refactor the entire auth module" | Agent, Plan first |
| "Redesign the database layer" | Agent, Plan first |$step3$::text,
                        'moreInfo', $links3$[
                            {"text": "Plan work with agents in VS Code", "url": "https://code.visualstudio.com/docs/agents/run/planning"},
                            {"text": "Approvals and permissions", "url": "https://code.visualstudio.com/docs/agents/run/approvals"},
                            {"text": "Custom agents in VS Code", "url": "https://code.visualstudio.com/docs/agent-customization/custom-agents"}
                        ]$links3$::jsonb)
                    WHEN s.section->>'title' = 'Step 4: Choosing the Right Model'
                         AND s.section->>'content' LIKE '%### Premium Requests%' THEN s.section || jsonb_build_object(
                        'content', $step4$GitHub Copilot gives you access to multiple AI models, each with different strengths. The model affects the quality and speed of the output, and how quickly you use up your allowance.

You can switch between models using the model picker in the chat input area.

![Model picker in VS Code](/images/github-copilot/models.png)

### Start with Automatic Selection

You don't have to pick a model yourself. In VS Code, choose **Copilot Fusion** in the model picker and keep the **Standard** effort level for everyday work: it selects a model for each task. If your picker offers **Auto** instead, choose that. Paid plans get a 10% discount on model costs with Auto.

On Copilot Free and Student, the model is always selected automatically.

Watch [How Copilot auto mode selects the best AI model](/github-copilot/videos/how-copilot-auto-mode-selects-the-best-ai-model-github-checkout) to see how this works.

### Tokens and AI Credits

Copilot measures usage in **GitHub AI Credits**, where 1 AI credit is $0.01 USD. Every request consumes **tokens**: what is sent to the model, what the model reuses from its cache and what it writes back. The price per token depends on the model, so the cost of a request depends on both the model and the size of the task. A quick question to a lightweight model can cost a fraction of a credit, while a long agent session with a powerful model costs many.

Every plan includes a monthly allowance of AI credits. It resets on the first day of the month and unused credits expire. On paid plans, code completions and next edit suggestions are unlimited and don't use credits.

Watch [Token-based billing: from premium request units to AI credits and tokens](/github-copilot/videos/github-copilot-token-based-billing) for the full story.

### Model Comparison

These are some of the models you can choose from. Which ones you see depends on your plan and on your organization's settings.

| Model | Good for | Relative cost | Plans |
|---|---|---|---|
| **GPT-6 Luna** | Quick questions and simple edits | Lowest | Pro and higher |
| **Claude Haiku 5.5** | Quick questions and simple edits | Lowest | Pro and higher |
| **GPT-6.1 Terra** | Everyday coding and agent tasks | Low | Pro and higher |
| **Gemini 4 Hydrogen** | Fast, multistep agent workflows | Low | Pro and higher |
| **Claude Sonnet 5.6** | Everyday coding and agent tasks | Medium | Pro and higher |
| **GPT-6.2 Sol** | Complex coding tasks | Medium | Pro+ and higher |
| **Claude Opus 5.6** | Long-running agent tasks and complex work | High | Pro+ and higher |
| **GPT-6.3 Astra** | Long, autonomous tasks and terminal work | Very high | Pro+ and higher |

*Models and prices change often. Check [GitHub's models and pricing](https://docs.github.com/en/copilot/reference/copilot-billing/models-and-pricing) for the current rates. "Higher" includes Max, Business and Enterprise.*

### Tracking Your AI Credit Usage

In VS Code, click the Copilot icon in the status bar to see how far you are towards the limits of your plan and when your allowance resets. On an individual plan, [your GitHub billing page](https://github.com/settings/billing) also shows the credits used per model under **AI usage**. With Copilot Business or Enterprise, you find your consumption in your Copilot settings on GitHub.

![AI credit usage in VS Code](/images/github-copilot/credit-usage.png)

### Recommended Models by Task

**For everyday coding tasks** - Use automatic selection, or pick **Claude Sonnet 5.6** or **GPT-6.1 Terra**.

**For complex or high-stakes tasks** - With Pro+ or higher, use **Claude Opus 5.6** or **GPT-6.2 Sol** for architectural decisions, large refactorings and subtle bugs, where getting it right the first time matters most.

**For quick questions and simple edits** - Use a lightweight model such as **GPT-6 Luna** or **Claude Haiku 5.5**. They cost a fraction of the larger models.

### General Advice

- Start with automatic selection
- Switch to a more powerful model when you notice the results struggling with complexity
- Use lightweight models for lookups and simple tasks to save credits
- Start a new chat for a new task: a long conversation sends more tokens with every request
- Avoid switching models in the middle of a chat: it resets the prompt cache and can cost more
- Use a higher thinking effort only when a task needs it, because it uses more credits$step4$::text,
                        'moreInfo', $links$[
                            {"text": "Choosing a model in VS Code", "url": "https://code.visualstudio.com/docs/agent-customization/language-models"},
                            {"text": "Usage-based billing for individuals", "url": "https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/billing"},
                            {"text": "Models and pricing", "url": "https://docs.github.com/en/copilot/reference/copilot-billing/models-and-pricing"},
                            {"text": "AI model comparison", "url": "https://docs.github.com/en/copilot/reference/ai-models/model-comparison"}
                        ]$links$::jsonb)
                    ELSE s.section
                END
                ORDER BY s.position)
            FROM jsonb_array_elements(json_data::jsonb->'sections') WITH ORDINALITY AS s(section, position)
        ))),
    updated_at = NOW()
WHERE key = 'getting-started'
  AND (json_data LIKE '%### Premium Requests%'
       OR json_data LIKE '%Unlimited completions and chat for individual developers%'
       OR json_data LIKE '%modes-picker.png%');

UPDATE product_features f
SET description = 'The billing unit of GitHub Copilot until June 2026: each plan had a monthly allowance of premium requests for the most capable models. It was replaced by token-based billing with GitHub AI Credits.',
    updated_at = NOW()
FROM products p
WHERE p.id = f.product_id
  AND lower(p.name) = 'github copilot'
  AND lower(f.name) = 'premium requests'
  AND f.description LIKE 'A monthly allowance of requests that unlock%';
