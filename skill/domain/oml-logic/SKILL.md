---
name: oml-logic
description: Load before you add or change server, client or service actions, REST (consumed or exposed), timers, BPT, email, roles, site properties or producer references in an OutSystems module. Logic traps and the spec keys to use.
---
# Logic

The 11 rules and the Standard loop in SKILL.md apply (rule 7 for roles and public elements). Details: `oml doc logic-rules`, then `rest`, `security`, `processes-timers-email` as needed.

Spec keys: `serverActions`, `restClients`, `timers`, `roles`, `siteProperties`. Recipes: edit-existing-flow, rest-client, expose-rest-api, form-with-validation (server part), timer-role-site-property, role-protected-screen (server part), send-email, references-from-producer. Existing elements: `oml describe`, then edits. Doubtful expression: `oml spec expr`.

## Must
- A server action that writes starts with a check that raises: Not<Role> when a role exists, else an owner check (record UserId = GetUserId()) with a user exception. The user id is GetUserId(), never an input.
- Consumed REST sits inside AllExceptions.
- A public element only by the exact Module.Name the user gave; expect PublicServerAction then.
- A breaking change to a published REST method: make v2.
- A secret lives only in a secret site property (the secret flag is Studio-only: tell the user).

## Traps
- Index and Substr start at 0. `/` gives Decimal. DiffDays(a,b) is b-a. Date against DateTime is an error. FormatDecimal takes 4 arguments.
- CheckXRole fails in a client expression: server execute and .HasRole.
- Lists are assigned by reference: use ListDuplicate.
