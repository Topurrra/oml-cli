# Review a story, trace a change or plan tests

[Back to the user guide](https://github.com/Topurrra/oml-cli/blob/main/docs/user/README.md)

A story says “Customers can cancel an order before it ships.” What happens if the warehouse has already started packing it? Can a customer cancel someone else's order? What happens to the payment?

Use the **analyst edition** of oml to find out what the application does today. Then ask your agent to help you write down what should change. You can do this without opening a flow in Service Studio.

**Already have a project?** Open its folder in your agent and [start with a question](#ask-about-the-application).

## Set up once

You need Service Studio 11 and the .NET 10 runtime on your computer. You can leave Studio closed when you work with files your team sent you.

1. Get the analyst ZIP for your computer from your team. Its name starts with `oml-readonly-`. Extract it and add the folder containing `oml.exe` (Windows) or `oml` (Mac) to your PATH. If your team set this up for you, go straight to the next step.
2. Open a new terminal and run `oml version`. Look for **analyst (read-only)**. Both editions use the name `oml`. If you don't see that label, check which copy your editor is using before you continue.
3. Run `oml create --ask`. Choose a new folder, for example `orders-review`. If your team's applications all start with `Shop_`, enter that as the application prefix. You can leave it blank. Pick your agent by number. For example, choose **3** for Codex to get only its instructions. Choose **6** for all agents or **0** for none. For Claude Code, Copilot and Codex, you can also turn on hooks to carry context across sessions. Review your choices and confirm to create the folder.
4. Open the new folder in your editor. Run `oml dashboard` in that folder. Under **Agent prompts**, open **First prompt**, choose **Copy** and paste it into your agent. You can also copy the text from `FirstPrompt.md` in the project folder.

Your agent can ask who you're writing for and how much detail you want. You can skip this or give a short answer.

> I work with the product owner and QA. Explain the business rule first. Put the module and action names at the end so developers can check them. Write acceptance criteria as Given, When, Then.

If you agree to save these preferences, oml keeps them on your computer for this project. Ask the agent to change or forget them at any time.

## Keep an existing project up to date

Open the project in the dashboard and find **Project skill and hook updates**. The default, **Auto**, updates unchanged project instructions and installed hooks on first use after an upgrade. Choose **Notify** to review changes first or **Off** to refresh manually. These settings leave your modules, drafts and memory alone.

Use **Refresh project** to apply safe changes now. If a file has local edits or oml cannot verify its original contents, it keeps the file and lists it for review. Compare those files with a fresh workspace before merging changes. Start a new agent session so it reads the updated instructions.

From a terminal, preview changes with `oml project refresh --dry-run` and apply them with `oml project refresh`.

## Give the agent the right modules

A module is one `.oml` file. For an order cancellation, you may need the checkout, warehouse and payment modules.

- **Your team sent you files.** Put the `.oml` files in `modules/`. If you received an application package (`.oap`), ask for the individual modules. Tell the agent which environment and date the files came from, if you know.
- **You have access to the environment.** Your team needs to start Service Studio with the oml bridge and sign in. The analyst edition can download modules once the bridge is running. In **Project settings** on the dashboard, check **Application prefix** and choose **Save settings**. The first prompt checks the bridge and downloads matching applications when signed in. If the prefix is missing, the agent asks before downloading. If you only need one, give its exact name.

> Download the Shop_Orders application into modules/. Tell me which modules you downloaded, which were already current and which you skipped. Leave any locally changed files alone.

If a download is unavailable, you can still use files your team provides. If the agent reports a skipped or missing module, ask which conclusions depend on it. A local file may differ from the version in production.

## Ask about the application

Start with a question you would ask a developer. You can use the same agent for each task below.

### Check a story before refinement

Paste the story into the chat or save it in `stories/` and give the agent the filename.

> Review “Customers can cancel an order before it ships.” Trace the Cancel button and the checks that run when the request reaches the server. Which order states allow cancellation? Who can cancel? Separate today's rules from the proposed change. Save a revised story, open questions and acceptance criteria in stories/cancel-order-review.md. Keep the original.

For example, suppose the agent finds that the button disappears when packing starts. **Packing and shipping are different events.** Ask the product owner whether a packed order can still be cancelled. Ask the agent to check what the server does if the customer opened the page before packing started.

### Trace the impact of a change

> If we allow cancellation during packing, which screens, background jobs and integrations could be affected? Draw the flow in architecture/cancellation.md. Show where stock is released and payments are reversed, if you can verify those steps. Mark any missing modules and list the teams we need to ask.

For a design review, ask for a short explanation beside the diagram. If the change depends on a platform feature, ask the agent to check the OutSystems documentation and link the relevant section.

### Check an integration requirement

Suppose the payment provider returns a single refund on success and a list of reasons on failure. A story that says “handle any response” leaves the team guessing what to show the customer.

> Compare the success and error examples in docs/refund-examples.md with the fields our application reads from the payment provider. Which responses can it handle today? Check the OutSystems documentation for the parts we are unsure about. List the missing examples and the decisions we need from the provider.

Use sample responses with customer details, account numbers and access tokens removed.

### Prepare test cases

> Use the agreed cancellation rules. Write scenarios in scenarios/ and test cases in test-cases/. Cover a second click, another customer's order, a warehouse update while the page is open and a payment reversal that times out. Link each test to a criterion and flag any expected result we haven't agreed on.

Here is one example **if the team agrees that shipped orders cannot be cancelled**.

| Step | Example |
|---|---|
| Given | A customer opens an order that is ready to ship. |
| When | The warehouse marks it shipped and the customer clicks Cancel on the still-open page. |
| Then | The order stays shipped. The customer sees why cancellation failed. |

These are proposed tests. Someone still needs to run them against the application.

### Write a guide for support

> Write a one-page guide in docs/cancelling-an-order.md. Explain when customers see Cancel, what messages they may see and when to contact the warehouse. Use the wording on the screens. Put technical references and anything we couldn't verify in reports/cancellation-sources.md.

## Before you share the result

Ask the agent to show which file, version and action support each important rule. Check that the draft distinguishes what the application does, what the team wants and what still needs a decision. When the modules change, refresh them and ask the agent to check the affected sections again.

Share just the reviewed document. The folder can include module files and project memory. The analyst edition can write local documents and download modules. It cannot edit the OutSystems implementation or publish it. Your permissions in Service Studio still apply when you use Studio directly.
