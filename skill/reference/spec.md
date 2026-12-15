# Spec reference

This file belongs to the `outsystems-oml` skill. It lists every spec key that `oml apply` accepts.

Every top-level key is optional. The parser accepts JSON comments but rejects trailing commas.
Use the documented camelCase spelling, especially inside raw node, widget, and platform objects.
Typed spec records accept case-insensitive property names. Raw object key checks can be case-sensitive.

Creation lists reuse existing names. Listing an existing element: new parts are added under the same rules as addParts; changed settings are refused.
New parts are attributes, static records, action inputs, outputs and locals, screen or block inputs, locals, aggregates, data actions, actions, events and event inputs, REST methods, and lifecycle handlers (such as `onParametersChanged`) the screen or block does not set yet.
A refused setting names the key and the edit op to use; settings of roles, site properties, timers, REST methods and module variables are compared too. A supplied `description` is applied; an input's `type` and `mandatory`, an event's `mandatory`, an attribute's `length`, `decimals` and `mandatory`, and the entity keys are set (the production rules decide, see Production rules below).
An existing flow is compared by node names and node count only (comments do not count). UI settings are replaced, and the report's `changed` lists them: a different `styleSheet` of a screen, block, email or theme, a text `title` of a screen, and new `requiredScripts`. Widgets, placeholders, layout, processes and other email settings are not compared: the report's `warnings` name what was not applied and the op that changes it (`replaceWidgets`, `addWidgets`). A restated screen or block aggregate is compared by `sources`, `maxRecords`, `fetch`, `timeout` and `onAfterFetch`; change filters, joins and sorts with edits.
An omitted `public` keeps the element's setting. `"public": true` makes an existing element public (also images, scripts and resources; a theme only through `edits.set`); `false` on an existing public element is allowed and listed in `breaking` (rule 4). The report's `changed` lists each existing element made public, by any path (`public of entity Sector`). A server action that becomes public, new or existing, adds a `PublicServerAction` new warning: confirm it with the user (rule 7). Service actions do not get this warning, because other modules call them by design; exposed REST methods have no public setting. A creation-list spec applied again on its own result saves and changes nothing.
Rule 4 is checked on every path (creation lists, `addVariables`, `addParts`, `set`, `remove`): on an existing public element apply saves and lists in `breaking` a new mandatory input, an input made mandatory, a type change, a removed input or output, any input change on a public client action or Reactive or Mobile block or screen, a new output except on server and service actions, and a new, removed or mandatory event or an event input type change on a public block, each with what the consumer modules must do.
A public element changed in place breaks the modules that use it until they refresh references. Check who uses it with `oml map uses <Element>` and tell the user. Never make a copy (`Block2`) to avoid the change (rule 4).
Edits are ordered operations. Repeating them is not an idempotent desired-state update.

Field notation in this reference names a nested key or an accepted value:

```text
kind: aggregate
kind: javaScript
kind: sql
isDefault: true
preparation: [ ...flow nodes... ]
referenceAliases: { "OutSystemsMaps.Type": "MapsType" }
set.properties
variable: expression
template: list / detail
template: list|detail
```

Use the complete JSON examples below when writing a spec.
For example, variable: expression means a variable key whose value contains an OutSystems expression.
A tree Api/Method lookup means the Api/Method path used by the tree command.

### Spec keys

One row per top-level key: what it creates or changes, and the section of this file that describes it. `oml spec` prints this list; `oml spec <key>` prints the section.

| Key | What it creates or changes | Section |
|---|---|---|
| `module` | Description, JavaScript, PNG icon, user provider and tenancy flags, existing default theme. | Module settings |
| `entities`, `structures`, `exceptions` | Data model. New entities get an `Id`. Entity `indexes`, identifier and options. | Data model |
| `staticEntities` | Static entities with records. | Static entities |
| `references`, `referenceAliases`, `removeUnusedDependencies` | Elements from producer modules, local names for them, and removal of unused ones. | References and aliases |
| `serverActions`, `serviceActions`, `clientActions` | Actions with inputs, outputs, locals and a `flow`. | Logic and flows |
| `tidyFlows` | Move nodes in existing flows selected by element paths or name patterns. | Logic and flows |
| `clientVariables`, `sessionVariables`, `systemEvents` | Module state and calls from platform lifecycle events. Module kind limits apply. | Module variables and system events |
| `onException`, `globalExceptionHandler`, flow `exceptionHandler` | Separate exception paths and a Reactive global handler. | Exception handling |
| `flow` nodes `aggregate` | Sources, joins, filters, sorts, group by (with group filters and sorts), calculated attributes, fetch, cache. | Queries |
| `flow` node `sql` | SQL statements with typed parameters and outputs. | SQL |
| `restClients`, `restServices` | Consumed and exposed REST APIs. | REST |
| `timers`, `roles`, `processes`, `siteProperties` | Platform elements, screen `access`. | Platform elements |
| `externalSites` | A UI flow's External Site: `name`, `url`, `flow` (MainFlow), `inputs` (its query string), `description`, `isFrequentDestination` (Traditional Web). A screen goes there like to a screen (onClick, destination node). | Platform elements |
| `screens`, `blocks` (Reactive, Mobile) | Screens, blocks, aggregates, actions, events, widgets. | Reactive UI and Mobile UI |
| `events`, `triggerEvent`, `onParametersChanged` | Block events: declare on a block, fire with a node, handle on each block instance. | Block events |
| `emails`, flow node `sendEmail` | Emails (Reactive, and Traditional Web with a `preparation`) and sending them from a server action or a Traditional process. | Emails |
| `tests` | Service Studio's test cases: `name`, `flow` (execute nodes, then `assert` nodes with `condition`), optional `setup`, `tearDown`, `description`. Listed again, a test that exists stays. Run them in Service Studio (Run Selected Test Case). | Platform elements |
| `entityDiagrams` | `name`, `entities` (names, or `"*"` for the module's). Listed again, a diagram gets the entities it lacks. | Platform elements |
| `uiFlows` | A UI flow's `comments` (text, or `{ text, isReminder }`) and, in Traditional Web, `entries` (`name`, `screen`, `isDefault`). Listed again: same text or name is the one there. | Platform elements |
| `screens`, `blocks` (Traditional Web) | Web screens with `preparation` and web widgets. | Traditional Web UI |
| `layout`, `placeholders`, `template` | Layout blocks and generated list or detail screens. | Layouts and scaffolding |
| `edits` | Changes to existing elements. | Edits |
| `edits` with `add`, `remove`, `move`, typed `set` | Any Model API object by type and member name: add a child with its `Create*` method, remove what the spec made, reorder a list. | Generic model operations |
| `edits` with `delete` | Deletion of elements. An existing entity or attribute is refused; any other existing element needs the user's yes (`needsApproval`). | Deletion |
| `copy` | Clipboard copy from read-only modules; explicit dependencies; IPP checks. | Copy, translations, resources, and folders |
| `locales`, `translate`, `translations` | Locales and module resource translations; file import where the host supports it. | Copy, translations, resources, and folders |
| `keepComments` | Keep comments in `styleSheet` and `javaScript` (removed by default). | Comments in styleSheet and javaScript |
| `images`, `scripts`, `themes`, `resources`, `folders`, `requiredScripts` | Content files, styles, folders, and screen/block script requirements. | Copy, translations, resources, and folders |

### Module settings

`module` changes supported module settings during the data phase. Every field is optional.
It does not rename the module or change its key or activation code.

```json
{
  "module": {
    "description": "Customer portal",
    "javaScript": "console.log('portal');",
    "icon": "assets/portal.png",
    "isUserProvider": false,
    "isMultiTenant": false,
    "defaultTheme": "PortalTheme"
  }
}
```

`description` and `javaScript` are literal strings. The flags are booleans.
`userProvider` takes the name of a producer module (`"userProvider": "Users"`) and sets the module's User Provider to it; this clears the `ImplicitSelfUserProvider` warning. The module must already reference that module (a `references` entry in the same spec is applied first); otherwise the spec is refused with that message.
Other settings: `useCookies`, `usesCache`, `useDefaultThemeExceptionHandler` (booleans); `serverRequestTimeout` (seconds, Reactive); `jQueryVersion`, `defaultTransition`, `webScreenRenderingMode` (a value name; a wrong one lists them); `webServicesNamespace`; the validation messages `mandatoryInput`, `invalidText`, `invalidInteger`, `invalidDecimal`, `invalidCurrency`, `invalidDate`, `invalidTime`, `invalidDateTime`, `invalidEmail`, `invalidPhone`, `invalidNumericPassword`; the mobile upgrade messages `upgradeComplete`, `upgradeFailed`, `upgradeFailedOnDataModel`, `upgradeFailedOnResources`, `upgradeRequired`, `upgradeRequiredWithDataLoss`. Messages are plain text. `inspect.module.settings` reads them back.
`icon` reads PNG bytes from a file path: relative to the spec's folder when the file is there, else to the CLI working directory.
`defaultTheme` is the exact name of an existing theme, including themes from module references.
The CLI selects the Traditional Web or Reactive/Mobile theme property for the module kind.
Missing or ambiguous themes, unsupported fields (including `dbms`, and `styleSheet`: a module has no style sheet, so use a theme), invalid icons, and model refusals are problems.
Any problem prevents saving. `inspect.module` reports the values and icon byte size after reopening.

### Data model

| Scope | Keys | Meaning |
|---|---|---|
| Root | `entities`, `structures` | Arrays of record definitions. |
| Record | `name`, `attributes`, `public`, `description` | Name; attribute array; public (new records: model default, private); optional description. |
| Attribute | `name`, `type`, `length`, `decimals`, `mandatory`, `default`, `description`, `deleteRule`, `label` | Type defaults Text; mandatory defaults false; default is an expression. Delete rule is for reference attributes only: Protect (default), Delete or Ignore. |
| Structure attribute | `jsonName`, `sendDefault` | `jsonName`: Name in JSON. `sendDefault`: Send Default Value, true or false; it is applied to the copy of the structure in a consumed REST API, and a structure no REST method of the spec uses gets a warning. |
| Entity | `identifier`, `autoNumber`, `labelAttribute`, `orderByAttribute`, `isActiveAttribute`, `exposeReadOnly`, `updateBehavior`, `multiTenant`, `exposeProcessEvents` | New and existing entities. On an existing one, changing `identifier`, `autoNumber` or `multiTenant` needs the user's yes (rule 5). Attribute names, booleans, and `changedAttributes` or `allAttributes` (`Optimized` and `Full` also work). |
| Entity | `indexes` | Array of `{ "name", "attributes", "unique" }`. Name defaults to `IX_<A>_<B>`; unique defaults false. |
| Root | `exceptions` | Array of user exception names. |
| Variable | `name`, `type`, `mandatory`, `default`, `description` | Shared variable shape. Type defaults Text. An input without `mandatory` is mandatory, as in Service Studio; set `"mandatory": false` for an optional input. Process inputs and extension parameters are optional unless set. Locals ignore `mandatory`. |

New entities get auto-number `Long Integer` `Id`, assigned as `IdentifierAttribute`. On a new entity, an attribute
named `Id` in the spec sets the type of that `Id`; a type other than Integer or Long Integer gets no auto number.
They need at least one other attribute. Entity attributes require basic or Identifier types.
Structures can also contain entity, structure, and list types.

`identifier` makes one of the entity's attributes the identifier and removes the default `Id`; the identifier becomes mandatory.
`autoNumber` sets auto number on the identifier (default: true for `Id`, false otherwise; only Integer or Long Integer).
Entities created by oml get Expose Read Only Yes and Update Behavior All Attributes (the model API defaults on 11.55.93).
The OutSystems docs list No and Changed Attributes as the defaults, so entities made in Service Studio may differ; set both keys when it matters.
With `changedAttributes`, an update writes only the attributes assigned after the record was read; a record built in logic
or copied whole updates nothing. Do not set `exposeReadOnly: false` on a public entity unless the user asks (rule 7).
Index column order is the `attributes` order. Index names use ASCII letters, digits and `_`. Unknown or repeated attributes are problems.
On an existing entity, indexes and attributes are added; an existing index with the same name is reused only when it is equal.
New non-unique indexes are fine. A unique index on an existing entity adds a `UniqueIndexOnExistingEntity` new warning: publish fails if production has
duplicate values, so ask the user to check for duplicates first.
The other entity keys change an existing entity too. A new `identifier`, `autoNumber` or `multiTenant` needs the user's yes (rule 5, `needsApproval`), also through `edits.set`.

Types use Service Studio names: `Text`, `Integer`, `Long Integer`, `Decimal`, `Boolean`, `Date`, `Time`, `Date Time`,
`Email`, `Phone Number`, `Currency`, `Binary Data`, `<Entity> Identifier`, `List of <type>`, or a record name.
An expression's text literal must include its OutSystems quotes:

```json
{
  "entities": [{ "name": "Customer", "attributes": [
    { "name": "Name", "length": 100, "mandatory": true },
    { "name": "Email", "type": "Email", "length": 250 }
  ], "indexes": [{ "attributes": ["Email"], "unique": true }] }],
  "structures": [{ "name": "OrderDto", "attributes": [
    { "name": "Caption", "default": "\"Hello\"" }
  ] }],
  "exceptions": ["InvalidOrder"]
}
```

#### Variables

`inputs`, `outputs` and `locals` of actions, screens, blocks and emails are arrays of variables with one shape:

| Key | Meaning |
|---|---|
| `name` | Required. |
| `type` | Defaults Text. A basic type (`Integer`, `Decimal`, `Boolean`, `Date`, `DateTime`, `Email`, ...), a record (`Order`), `Order Identifier`, `Order List`, or a structure. |
| `mandatory` | Inputs only. An input without it is mandatory, as in Service Studio; `"mandatory": false` makes it optional. Locals ignore it. |
| `default` | An expression, so text goes in quotes: `"default": "\"New\""`. |
| `description` | Optional. |

`"locals": [{ "name": "Rec", "type": "Order" }, { "name": "Count", "type": "Integer", "default": "0" }]`. Add variables to an existing element with the `addVariables` edit (actions) or `addParts` (screens and blocks).

### Static entities

| Scope | Keys | Meaning |
|---|---|---|
| Root | `staticEntities` | Static entity definitions. |
| Static entity | `name`, `attributes`, `records`, `public`, `description` | Attributes use the data model shape. |
| Record | `identifier`, `label`, `order`, `isActive`, `values` | Defaults: label = identifier; order = assigned ID; isActive = true. |

The CLI creates mandatory Integer `Id`, Text `Label` of length 50, Integer `Order`, and Boolean `Is_Active`.
All four default attributes are mandatory.
Named attribute definitions can customize defaults during creation. All record types exist before attribute type resolution.
IDs use the first unused positive integer. Existing entities must have `EntityKind == Static`.
Existing attributes and records are reused without retyping or changing values.
`values` maps real attribute names to OutSystems expressions. It cannot override `Id`.
Use `<StaticEntity> Identifier`, such as `Status Identifier`, and record expressions such as `Entities.Status.Active`.
`inspect.staticEntities` reports record identifiers and stored expressions. See `tests/static.json`.

```json
{
  "staticEntities": [{ "name": "Status", "attributes": [{ "name": "Color", "length": 20 }],
    "records": [{ "identifier": "Active", "label": "Active", "order": 1, "isActive": true,
      "values": { "Color": "\"#16a34a\"" } }]
  }]
}
```

A new static entity takes the shape of an `Id` attribute in the spec: Integer (default), Long Integer or Text. With a Text `Id`, a record's id is its `identifier`.

### References and aliases

| Scope | Keys | Meaning |
|---|---|---|
| Root | `references` | Import public elements before resolving types and building logic. |
| Import | `producer`, `elements`, `module`, `extension` | Producer path; exact name array, or `"*"` for all supported public elements. A `.xif` producer imports extension actions; call them with `execute` or, for a function, in an expression. `module`: copy the reference that the `.oml` in `producer` already has to that module or extension (platform extensions too), so the producer file is not needed: data and actions only, from a module of the same environment. `extension` does the same for an extension. |
| Root | `referenceAliases` | Map qualified referenced names to new local names before creating data. |

```json
{
  "references": [{ "producer": "C:\\exports\\Producer.oml",
    "elements": ["Customer", "GetCustomerById", "CustomerCard", "OrderDto", "SupportRole"] }],
  "referenceAliases": { "OutSystemsMaps.Type": "MapsType" }
}
```

Without the producer file, copy what another module of the same environment already references (here `Text` is a platform extension):

```json
{ "references": [{ "producer": "OrdersCore.oml", "module": "Text", "elements": ["Regex_Replace"] }] }
```

To import every supported public element:

```json
{ "references": [{ "producer": "Producer.oml", "elements": "*" }] }
```

Supported kinds include entities, structures, server/service/client actions, blocks, screens, roles, and themes.
User exceptions require a public shareable contract; Service Studio 11.55.92 does not expose one.
Names must be exact and unique in the producer module. Relative paths use the CLI working directory.
Producer files stay read-only. Missing elements extend an existing reference; imported global keys are reported as `existing`.
Existing signatures are not refreshed. Any import refusal prevents saving.
`inspect.references[].elements` lists imported names and kinds.

Use the producer version deployed in the target environment. A mismatch can cause publish failure or stale references.
After publishing the producer, refresh references through Service Studio.
The CLI does no tenant lookup, download, module-signature resolution, or IPP bypass.
See reference/model-api.md section 13.1 for the API contract.

Names can use `Module.Name` for actions, blocks, screens, entities, structures, roles, and types.
Examples include `CoreServices.Customer Identifier` and `List of CoreServices.Customer`.
Plain names prefer owned elements, then a unique reference. Ambiguity reports qualified candidates and refuses the change.
The module can rename a second same-named reference to `Customer2`; use its actual local name.

Aliases only rename writable referenced elements added by this spec. Renaming a reference already present in the source is refused (it belongs to the referenced module). They do not change the producer module or replace the reference.
A repeated alias reuses the alias name. Later specs and expressions must use that name.
Refused or silently renamed aliases become problems.


#### Comments in styleSheet and javaScript

`apply` removes comments from every inline `styleSheet` and `javaScript` value before it builds anything (a value read from a file keeps them, see Code from files):

- CSS: `/* ... */` comments are removed. `/*! ... */` comments stay (use them for license notices).
- JavaScript: `/* ... */` comments and lines that start with `//` are removed. A `//` after code on the same line stays, because it can be part of a URL or a regular expression.
- Text inside quotes is never changed.
- The report shows `commentsRemoved` (number of characters).
- Set `"keepComments": true` at the top of the spec to keep all comments.

#### Code from files

`javaScript`, `styleSheet`, `sql`, `expression` and `value` can be `{ "file": "relative/path" }` instead of a string. The value is the file's text: read as UTF-8 (or UTF-16 with a BOM), the BOM removed, nothing else changed, so quotes, backslashes, template literals and unicode stay as written. Comments in a file are kept (`keepComments` is only for inline text). Service Studio stores line ends as LF.

```json
{ "clientActions": [{ "name": "RenderChart", "flow": [
    { "kind": "javaScript", "name": "Draw", "javaScript": { "file": "code/chart.js" } } ] }],
  "blocks": [{ "name": "Chart", "styleSheet": { "file": "code/chart.css" } }] }
```

- The path is relative to the spec file's folder. With several specs (`oml apply` with more spec files, or `oml batch`), each spec reads its own files.
- The file must be inside the spec's folder or below it. An absolute path, a drive, a `:`, a `..` that leaves the folder, and a symbolic link or junction on the way to the file are refused. A hard link cannot be told from a normal file and is not detected.
- Refused too: a folder, a Windows device name as the base name before the first dot (`NUL`, `nul.js`, `CON`, ...), a file over 2 MB, text that is not valid UTF-8 or UTF-16, and a NUL character (U+0000).
- Keys that start with `_` or `$` are notes; a file value there is not read.
- `oml spec check` reports these problems and a file value on another key. Apply refuses the same before it loads the module.
- Other path keys are different: `images`, `scripts` and `resources` (`file`), `module.icon`, `copy` (`from`) and `translations` (`import`) take a plain path, not `{ "file": ... }`. A relative path there means a file in the spec's folder when one exists, else in the CLI working folder; an absolute path is allowed. When both folders have the file with different content, the spec's is used and `warnings` says so. `references` paths use the working folder only. A theme's `styleSheet` takes CSS text, a plain path or `{ "file": ... }`.

#### Remove unused dependencies

This is the same as **Remove Unused Dependencies** in the Service Studio module context menu.

```json
{ "removeUnusedDependencies": true }
```

- It removes unused referenced elements and references to modules that become empty. Only references to producer modules are removed; elements of this module are never touched. Referenced elements hold no data in this module, so the production rules allow this.
- It runs after all other spec keys, so elements that the same spec starts to use are kept.
- The report has `removedDependencies`: `modules` (modules removed completely) and `elements` (removed elements per module that is still referenced).
- Running it again on the result removes nothing.
- Like every `apply`, the result is a staged file, and nothing is saved when new errors appear.
### Module variables and system events

`clientVariables` and `sessionVariables` are additive arrays. Each item has `name`, `type` (default `Text`), and optional `default` expression. Existing names are reused; a different `type` or `default` is refused. New variables exist before any action expression is bound.

```json
{
  "clientVariables": [{ "name": "Status", "default": "\"Ready\"" }],
  "clientActions": [{ "name": "Init", "flow": [
    { "kind": "assign", "assign": { "Client.Status": "\"Started\"" } }
  ] }],
  "systemEvents": { "onApplicationReady": "Init", "onApplicationResume": "Init" }
}
```

Reactive/Mobile supports client variables. Traditional Web supports session variables, read and written as `Session.Name`. Service Studio 11.55.92 refuses session variables in Reactive and Service modules. Optional `isSecure` is accepted only when the installed variable API exposes that property. This build does not; supplying it reports a problem.

`systemEvents` maps event names to action names. `onApplicationReady` and `onApplicationResume` call a client action in Reactive/Mobile. `onSessionStart` and `onBeginWebRequest` call a server action in Traditional Web. Qualified `Module.Action` names work for referenced actions. The CLI creates a Start, Execute and End body for each event. The action must need no mandatory arguments. An existing event that already calls the same action is reused; another one is refused: edit its flow instead. Unsupported module kinds, wrong action types and unknown event names report problems and prevent saving. Reactive application events need a Screen to execute at runtime.

### Exception handling

Use `exceptionHandler` in any supported action `flow`, including screen and data actions:

```json
{
  "serverActions": [{ "name": "Work", "flow": [
    { "kind": "comment", "text": "Main path ends before recovery" },
    { "kind": "exceptionHandler", "name": "OnDatabase", "exception": "DatabaseException",
      "abortTransaction": true, "logError": true, "next": "End" }
  ] }]
}
```

Handlers are separate entry points. Start and ordinary nodes never connect to a handler or comment. A missing `next` continues to the next node in that handler path. The path ends before the next handler. `next: "End"` creates a separate End for each handler. Handler paths must not join the main path or another handler path. Place main-path nodes before the first handler. Use unique names for explicit End nodes. Only one handler per exception is allowed in an action. Use action inputs and locals for recovery data; main-path node outputs are outside the handler path.

`exception` accepts API names such as `AllExceptions` and `DatabaseException`, a local user exception, or an available `Module.Exception`. It is required. `abortTransaction` and `logError` use the installed model defaults when omitted.

To add a handler to an existing action without changing Start:

```json
{ "edits": [{ "op": "addExceptionHandler", "action": "Work", "flow": [
  { "kind": "exceptionHandler", "name": "OnError", "exception": "AllExceptions", "next": "End" }
] }] }
```

The flow must start with `exceptionHandler`. `insertNodes` also accepts handler nodes after the inserted main path. All normal connector and validation rules still apply.

`onException` creates a UI-flow exception action (Reactive, Mobile and Traditional Web); an array of them creates one per UI flow. In Traditional Web the handler path cannot end with `end`; end it with a `destination` to a screen. `name` defaults to `OnException`, `flow` defaults to `MainFlow`, `locals` uses the shared variable shape, and `nodes` holds flow nodes. It has no Start. It must contain at least one exception handler:

```json
{
  "onException": { "name": "HandleError", "flow": "MainFlow", "nodes": [
    { "kind": "exceptionHandler", "name": "OnAllErrors", "exception": "AllExceptions" },
    { "kind": "message", "message": "\"Something went wrong\"", "type": "error" }
  ] },
  "globalExceptionHandler": "MainFlow/HandleError"
}
```

One OnException action is allowed per UI flow. An existing same-named action is reused. `globalExceptionHandler` accepts an existing OnException action name or path. It also accepts a module client action name. For a client action, the CLI creates `MainFlow/Handle<ActionName>` with an AllExceptions handler that calls it. An occupied MainFlow handler slot reports a problem. `globalExceptionHandler` requires a Reactive/Mobile module.

### Additional flow nodes

These use the installed typed node API and the normal expression-last order:

| Kind | Keys | Limits on Service Studio 11.55.92 |
|---|---|---|
| `comment` | `text`, optional `isReminder` | No connectors. Text is plain text. A spec name does not persist because the node has no Name or Label. A comment annotates the node after it in the list: a new comment goes left of that node, on its row; one with no node after it goes on the Start row, right of the flow. |
| `message` | `message`, `type`: `info`, `success`, `warning`, `error` | Message is an expression. Verified in client actions. |
| `download` | `fileContent`, `fileName`, `mimeType`, optional `saveToDisk` | Expressions; terminal node. Verified in Traditional Web screen actions. |
| `ajaxRefresh` | `widget`, optional `animationEffect` (None, Highlight, Fade, VerticalSlide), `rowNumber` | Traditional Web screen and block actions only. `widget` names a widget or block instance of that screen. |
| `attachFile` | `fileContent`, optional `fileName`, `mimeType` | Only in a Traditional Web email's `preparation`. Expressions. |
| `excelToRecordList` | `fileContent`, `sheetName`, `dataType`: `List of <record type>` | Expressions plus list type. Verified in server actions. The records are the node's name itself, with no `.Result`: a `forEach` with `"recordList": "Parse"`, then `Parse.Current.<Attribute>`; `Parse.Length`. |
| `recordListToExcel` | `recordList`, `attributeSelection`: array of field paths such as `Label` | At least one field is required. Selections bind after the list expression. |
| `sendEmail` | `email`, `from`, `to`, optional `cc`, `bcc`, `logContent` (Traditional Web only), `attachments` (Reactive: a `List of Attachment`, the system structure with FileName, FileContent, MimeType), `args` | Reactive: server actions only. Address values are expressions; args map email input names to expressions. See Emails. |

Missing elements, unsupported node scopes and model refusals prevent saving. These checks verify the saved model; they do not send email, process a workbook, or download a file at runtime.

### Emails

`emails` creates emails in a UI flow (default `Emails`, created if missing):
`[{ "name", "subject", "flow", "inputs", "locals", "widgets", "styleSheet", "description", "preparation" }]`. `subject` is required and is an expression.

- An email sees only its own inputs and locals. Load data in the server action and pass it as inputs.
- Allowed widgets: Container, Expression, If, Image, Link, List, TableRecords (with HeaderCell and RowCell), Text. Apply refuses any other widget, at any depth.
- Keep the CSS small. Mail clients clip large mails. oml creates no email theme, so the flow uses the module's default theme. In Service Studio, give the email flow a light theme, not the OutSystems UI theme.
- Traditional Web: Traditional widgets, no `styleSheet` (the theme styles it), and an optional `preparation` flow that runs before the email renders. `attachFile` there adds an attachment. Email inputs cannot be Binary Data; load the file in the preparation.

`sendEmail` sends an email from a server action. In Reactive and Mobile, the model API cannot place a Send Email node in any server action. oml creates Service Studio's own send action for the email once, `Send<Email>`, with the inputs `From`, `To`, `CC`, `BCC` and the email's inputs. Each `sendEmail` node becomes a call to it. An email input named From, To, CC or BCC is refused.

```json
{ "emails": [{ "name": "Welcome", "subject": "\"Welcome \" + Name", "inputs": [{ "name": "Name", "type": "Text" }],
    "widgets": [{ "type": "Expression", "value": "\"Hello \" + Name" }] }],
  "serverActions": [{ "name": "SendWelcome", "inputs": [{ "name": "To", "type": "Email" }, { "name": "Name", "type": "Text" }],
    "flow": [{ "kind": "sendEmail", "email": "Welcome", "from": "\"team@example.com\"", "to": "To", "args": { "Name": "Name" } }] }] }
```

Sending only queues the mail. SMTP is set up in Service Center. Use a From address of your own mail domain. `describe` shows its subject and widgets. See `recipes/send-email.jsonc`.

### Logic and flows

`apply` automatically lays out every new logic or BPT process flow, exception handler paths
included. In an existing flow the spec changes, it places only the new and moved nodes at the change
(what is below or beside them moves down or right to make room); other existing flows keep their
positions. A comment moves with the node it sits beside.
The main path runs down; at an If the branch that exits (End, Raise) or holds a short body that rejoins goes right
on the If's row and the branch that continues runs down, whichever of True or False it is.
Switch branches use separate columns, loop bodies run to the right, and exception handlers sit beside
the main flow. Checks that fail into one shared Raise (or End) run straight down, with the Raise right of the middle check.
A big Switch whose cases end (a comb) leaves room between the Switch and its cases for the case conditions. Shared joins and End nodes sit below their incoming branches.
In a loop body, a short path from an If to an End or Raise runs along the For Each's row; a body that starts with an If or
Switch with two branches that each return draws them as lobes, one on the row above the For Each and one below; a two-node
body of a For Each that several paths join sits half a row above and below its row. A plain chain that rejoins stays on
the main path while a longer branch with logic goes beside it (not within a run of checks); an End that three side-by-side
paths reach sits between them on one row. Layout changes positions
through the typed Model API; it keeps the connectors and expressions, with one exception: a whole-flow layout (new flows,
`tidyFlows`) gives a path its own End when the End it shares would sit two or more columns or three or more rows away
(only plain logic-flow Ends without a description); the report's `endsAdded` counts them. Edits never add Ends.

#### tidyFlows

Use the root key `tidyFlows` to move the nodes of selected existing flows without changing their logic:

```json
{ "tidyFlows": ["Fx*", "Showcase/CopyText"] }
```

Each entry is an element path to an editable action, preparation, process or other logic flow,
or a case-sensitive name/path pattern with `*`. `"*"` selects all local editable flows, including
nested flows. Use the qualified paths from `oml tree` when names are ambiguous. Empty entries,
paths to non-flow elements, and patterns with no matches are errors. This is an explicit request
to lay the selected flows out whole (flows an apply creates are laid out whole without it; edits to an existing flow only
place the new nodes at the change). The layout follows how developers draw: the main path runs down; at an If the branch that
exits or is short goes right on the If's row; a loop body sits right of the For Each; an exception handler sits right of the
main flow. Positions snap to Studio's grid, with the flow's own row and column steps, or 8 and 9 grid steps when it has none.
Start stays where Studio puts it (y 800, half a grid step off); every other node sits exactly on the grid, also after an edit.
Comments keep their place next to their node. The typed API does not expose rendered text bounds, so very long labels
or expanded comments can extend beyond the reserved space.

#### Actions and flow nodes

| Scope | Keys | Meaning |
|---|---|---|
| Root | `serverActions`, `serviceActions`, `clientActions` | Action arrays. Module kinds must support the action type. |
| Action | `name`, `public`, `function`, `description`, `inputs`, `outputs`, `locals`, `flow` | Public and function default false. Variables use the shared variable shape. |
| Every node | `kind`, `name`, `next` | Kind required; name defaults to kind, except execute defaults to the callee name. Next defaults to the following node, then End. |
| Assign | `assign` | Map variable expressions to value expressions. Without a `name`, the node gets a short label as developers write one: `Set Total`, `Set Total, Count`, `Set Total and 2 more` (fields of one record: `Set Rec`). A label is not a name: several Assigns can show the same one, and no target names it. |
| If | `condition`, `true`, `false` | Boolean expression and required branch names. |
| For Each | `recordList`, `cycle`, `next` | Source list, required body target, and target after the loop. |
| Switch | `cases`, `otherwise` | Ordered Boolean cases; otherwise required. Each case has `condition` and `next`. |
| Execute | `action`, `args` | Action name; parameter-name-to-expression map. |
| Entity actions (outputs) | `execute` of `CreateOrder`, `CreateOrUpdateOrder`, `UpdateOrder`, `GetOrder`, `GetOrderForUpdate`, `DeleteOrder` | Every entity has them. Create, CreateOrUpdate and Update take `Source` (the record); Create and CreateOrUpdate output `Id`. Get and GetForUpdate take `Id` and output `Record`. Delete takes `Id`. Read an output by the node's name: `Saved.Id`, `Found.Record.Order.Name`, never `Found.Order` or `Found.Record.Name`. Outputs of a call are read-only: assign them to a local first. `oml spec check` flags both mistakes. |
| Refresh Data | `dataSource`, `args` | Aggregate or data action in the owning screen/block; optional data-action inputs. |
| Destination | `screen`, `args` | Navigation target and inputs; terminates the path. |
| Raise Exception | `exception`, `message` | Exception reference and message expression; terminates the path. |
| JSON nodes | jsonDeserialize: `jsonString`, `dataType` (a structure or entity, not a basic type). jsonSerialize: `data` | Outputs: `<Node>.Data` for jsonDeserialize, `<Node>.JSON` for jsonSerialize. Example: `{ "kind": "jsonDeserialize", "name": "Parse", "jsonString": "Body", "dataType": "ChatResponse" }`, then `Parse.Data.Id`; `{ "kind": "jsonSerialize", "name": "ToText", "data": "Request" }`, then `ToText.JSON`. |
| Exception handler | `exception` | In the handler's path read the error as `<Handler>.ExceptionMessage` (the node's name), not `AllExceptions.ExceptionMessage`; `oml spec check` flags that. |
| JavaScript | `javaScript`, `inputs`, `outputs`, `args` | Raw script, typed variables, and input expressions. |

Node kinds include `assign`, `if`, `forEach`, `switch`, `aggregate`, `sql`, `execute`, `refreshData`, `destination`,
`raiseException`, `end`, `jsonDeserialize`, `jsonSerialize`, and `javaScript`.
A node without a `name` (other than `end`) never clashes with another: an Assign gets a `Set ...` label, a call its action's
name (numbered by the model when taken), other kinds Studio's default; link to it by its path (`If[0]`, `ForEach[1]`).
Other installed kinds resolve as `I<Kind>Node`. Other node keys use installed setters or writable properties.
Check them before use:

```powershell
oml spec model-types "OutSystems.Model.Logic.Nodes.I*Node"
```

Start and End are created when needed. An End named `End` reuses the implicit End.
On Service Studio 11.55.92, switch otherwise must differ from case targets. Use a separate End or branch node.
Assignment pairs are applied in object order. Execute selects client/server node types for ordinary, service, CRUD, or referenced actions.
(System) actions: a server flow may `execute` ListAppend, ListAppendAll, ListClear, ListInsert, ListRemove,
ListDuplicate, LogMessage, CommitTransaction, AbortTransaction and the other (System) server actions the module does
not reference yet; oml adds them to the (System) reference from Service Studio's tutorial module and says so in
`warnings`. A client flow needs (System)'s client actions: add them in Service Studio (Manage Dependencies > (System)),
or copy them from a module that has them with `references` and `"module": "(System)"`.
For Each expressions use the source list's `.Current` and `.CurrentRowNumber`, never the loop label.
All action signatures exist before flows. Generated CRUD actions can be called within the same apply run.
The model can rename GetOrders to `GetOrdersByCustomerId` after source/filter assignment.
The CLI restores aggregate names before binding downstream expressions.

```json
{
  "serverActions": [{ "name": "CreateOrderFor",
    "inputs": [{ "name": "CustomerId", "type": "Customer Identifier" }, { "name": "Total", "type": "Decimal" }],
    "outputs": [{ "name": "OrderId", "type": "Order Identifier" }],
    "locals": [{ "name": "Rec", "type": "Order" }],
    "flow": [
      { "kind": "if", "name": "ValidTotal", "condition": "Total >= 0", "true": "Prepare", "false": "Invalid" },
      { "kind": "assign", "name": "Prepare", "assign": { "Rec.CustomerId": "CustomerId", "Rec.Total": "Total" } },
      { "kind": "execute", "action": "CreateOrder", "args": { "Source": "Rec" } },
      { "kind": "assign", "assign": { "OrderId": "CreateOrder.Id" }, "next": "End" },
      { "kind": "raiseException", "name": "Invalid", "exception": "InvalidOrder", "message": "\"Total must be >= 0\"" }
    ]
  }]
}
```

This example requires Customer, Order with CustomerId/Total, and InvalidOrder in the source or the same spec.

```json
{ "kind": "refreshData", "dataSource": "JoinedOrders" }
```

`apply` syntax-checks each new or changed JavaScript node and Script with Service Studio's `node.exe` and refuses to save on an error (`JavaScriptSyntax`, with line and column). It does not run the script or test browser behavior.
Scope DOM work to a block root ID, respect reduced motion, and clean up work when removed.
Avoid global listeners.

```json
{ "kind": "javaScript", "name": "Animate", "javaScript": "console.log($parameters.Caption);",
  "inputs": [{ "name": "Caption", "type": "Text" }], "args": { "Caption": "\"Ready\"" } }
```

### Queries

Use these keys on a flow aggregate or screen aggregate:

| Key | Shape or rule |
|---|---|
| `name` | Aggregate name. Existing aggregates remain unchanged through creation lists. |
| `sources` | Array of entity names. An entity of another module may be written `Module.Entity`; the source is still named `Entity`, and expressions write `Entity.Attribute`, never `Module.Entity.Attribute`. SQL `outputs` follow the same rule. |
| `joins` | Array with type, left, right, condition. Endpoints name entries in sources (`Entity` or `Module.Entity`). |
| `filters` | Array of Boolean expressions. |
| `sorts` | Array with attribute expression, optional descending and dynamic booleans. |
| `groupBy` | Array of expressions, or `{ "attribute", "as" }` objects to name the group. |
| `aggregates` | Output definitions with name, function, attribute. Functions: Count, Sum, Avg, Min, Max; case-insensitive. |
| `calculated` | Pre-group attributes with name and expression. |
| `groupFilters`, `groupSorts`, `groupCalculated` | After grouping: filters (HAVING), sorts, and calculated attributes. They use group and aggregate names. |
| `maxRecords`, `startIndex` | Number or expression string. |
| `fetch` | Screen and block aggregates: `atStart` (default) or `onDemand` (runs only on refreshData). |
| `onAfterFetch` | Screen and block aggregates: name of a screen action of the same screen or block to run after each fetch. |
| `cacheInMinutes` | Whole number of minutes the server keeps the result. Aggregates in server actions only; screen and block aggregates refuse it. |
| `timeout` | Whole number of seconds; any aggregate. |

`joins.type`: `only with` = Inner; `with or without` = Left; `with` = Full.
Joins are explicit. Even Count needs an attribute, such as `Order.Id`.
Grouped output comes from groupBy and aggregates. Output names must be unique; automatic renames become problems.
A group's name (ASCII letters, digits and `_`) is the attribute name of a plain path (`Order.CustomerId` gives `CustomerId`). For any other
expression it is the first and last names in it (`Year(Order.PlacedOn)` gives `YearPlacedOn`); set `as` for a better name.
Read grouped rows by name: `GetTotals.List.Current.BirthYear`. A dynamic sort is a Text expression evaluated at run time,
such as a local `SortBy` holding `"Order.Total DESC"`; a plain sort names an attribute. With `groupBy`, sort the rows in `groupSorts`
by a group or aggregate name; `sorts` on a group's attribute is stored as that group sort (apply says so), on any other attribute it is refused.
The CLI binds source and join references before query expressions.

```json
{
  "kind": "aggregate", "name": "JoinedOrders", "sources": ["Order", "Customer"],
  "joins": [{ "type": "only with", "left": "Order", "right": "Customer", "condition": "Order.CustomerId = Customer.Id" }],
  "filters": ["Order.Total >= 0"], "groupSorts": [{ "attribute": "CustomerId", "descending": true }],
  "groupBy": ["Order.CustomerId"],
  "aggregates": [{ "name": "Total", "function": "Sum", "attribute": "Order.Total" }],
  "calculated": [{ "name": "Label", "expression": "Customer.Name" }], "maxRecords": 50
}
```

```json
{
  "kind": "aggregate", "name": "ByYear", "sources": ["Order"], "cacheInMinutes": 10,
  "groupBy": [{ "attribute": "Year(Order.PlacedOn)", "as": "Year" }],
  "aggregates": [{ "name": "Orders", "function": "Count", "attribute": "Order.Id" }],
  "groupFilters": ["Orders > 1"], "groupSorts": [{ "attribute": "Year", "descending": true }]
}
```

Change an existing aggregate with the edit ops `addToAggregate`, `set` and `delete` (see Edits).

Tree includes join endpoints/types, aggregate functions, refresh/navigation/event ref, and argument parameter ref.
Switch connector targets come from Link. Tree uses node labels when Name is absent.

### SQL

SQL nodes work where the installed model allows `ISQLNode`, including server flows and Traditional Web Preparation.
They also work in `edits.insertNodes`.

Statements containing DELETE, UPDATE, TRUNCATE, DROP, ALTER, or MERGE as whole SQL keywords need the user's yes (rule 6): apply stops with `needsApproval`, and saves with `--user-approved` (or `autoApprove.dataDeletion`). Case does not matter. String literals, quoted identifiers, and comments are ignored. SELECT and INSERT are free. This applies to new, edited, and copied SQL nodes. SQL that was already in the module and is not changed is left alone.

| Key | Meaning |
|---|---|
| `kind`, `name`, `sql` | Use sql as kind; SQL statement string. |
| `params` | Array with name, type, value, optional expandInline. Basic/Identifier types; default Text. Value is required. |
| `outputs` | Entity/structure names in SQL column order. The SELECT's columns fill a structure's attributes by position, not by name: list them in the structure's order (validation does not catch a mismatch; the values land in the wrong attributes at run time). |
| `maxRecords` | Number or expression string. |

```json
{ "kind": "sql", "name": "GetTopCustomers",
  "sql": "SELECT {Customer}.* FROM {Customer} WHERE {Customer}.[Name] LIKE @Pattern",
  "params": [{ "name": "Pattern", "type": "Text", "value": "\"%\" + Search + \"%\"", "expandInline": false }],
  "outputs": ["Customer"], "maxRecords": 50 }
```

Read rows as `GetTopCustomers.List.Current.Customer.Name`. Structure outputs use their structure name in the same position.
The CLI creates inputs and ordered outputs before statements, arguments, and downstream expressions.
`expandInline` uses the installed API property. True inserts raw SQL; use only trusted or sanitized values.
Model validation does not execute SQL or verify database-specific results.

### REST

Export exposed API documentation with `oml openapi`; see `oml doc commands#openapi`.

| Scope | Keys | Meaning |
|---|---|---|
| Root | `restClients`, `restServices` | Consumed and exposed REST integrations. |
| Integration | `name`, `baseUrl`, `actions` | Optional base URL; method definitions. |
| Exposed integration | `authentication`, `internalAccessOnly`, `onAuthentication`, `onRequest`, `onResponse` | `none` (default), `basic` or `custom`. Basic gets an `OnAuthentication` with Username and Password inputs. In a module that references Users, Basic must be set in Service Studio (it fills the flow from a template the headless model lacks); apply refuses it there. `onAuthentication`: `{ "locals", "flow" }`. Apply warns when a new API leaves `authentication` out and is not internal only; `"none"` records the decision. An existing API keeps its settings (rule 7). `onRequest` and `onResponse` (`{ "locals", "flow" }`) read `Request` and set `CustomizedRequest`, or read `Response` and set `CustomizedResponse`. |
| Consumed integration | `onBeforeRequest`, `onAfterResponse` | `{ "locals", "flow" }`. The flows read `Request` and set `CustomizedRequest`, or read `Response` and set `CustomizedResponse`. |
| Consumed integration | `openapi` | A Swagger 2.0 or OpenAPI 3 JSON file next to the spec. A new API gets every method, parameter, structure and enum, by Service Studio's own importer; `baseUrl` and `actions` apply after it. Nothing is fetched; `$ref` to another file and YAML are refused. Unsupported parts (security schemes, several types) are in `warnings`; `UnusedCustomStructure` for an unused error schema is expected. Not imported again once the API exists. |
| Method | `name`, `method`, `url`, `inputs`, `outputs`, `flow`, `locals` | HTTP verb defaults GET. Exposed methods support action flows and local variables. |
| Parameter | `name`, `type`, `location`, `headerName`, `mandatory` | Type defaults Text; mandatory defaults false, except URL inputs. |

Input locations: url, query (default), header, body. Output locations: body (default), header.
URL inputs need matching `{Name}` placeholders and become mandatory.
Consumed query inputs append `Name={Name}` unless the placeholder exists; exposed query inputs use Receive In = URL without a path token. Headers use the wire name from headerName.
Consumed body formats: Text = plain text; Binary Data = binary; structure/list = JSON.
Use one body parameter. Wrap multiple fields or other scalar types in a structure.

```json
{
  "structures": [{ "name": "ForecastDto", "attributes": [{ "name": "Temperature", "type": "Decimal" }] }],
  "restClients": [{ "name": "Weather", "baseUrl": "https://api.example.com", "actions": [
    { "name": "GetForecast", "method": "GET", "url": "/forecast/{City}",
      "inputs": [{ "name": "City", "location": "url" }, { "name": "Days", "type": "Integer", "location": "query" },
        { "name": "ApiKey", "location": "header", "headerName": "X-Api-Key" }],
      "outputs": [{ "name": "Response", "type": "ForecastDto" }] }
  ] }],
  "restServices": [{ "name": "StatusApi", "actions": [
    { "name": "GetStatus", "method": "GET", "url": "/status/{Id}",
      "inputs": [{ "name": "Id", "type": "Long Integer", "location": "url" }],
      "outputs": [{ "name": "Status", "type": "Text" }],
      "flow": [{ "kind": "assign", "assign": { "Status": "\"ok\"" } }] }
  ] }]
}
```

Other installed HTTP verbs, including POST, PUT, and DELETE, are supported.
Types resolve after the data phase, including same-spec structures.
On Service Studio 11.55.92, consumed structures must be client-owned.
The CLI recursively copies structures and lists as `<Client><Structure>` DTOs and refuses global name clashes.
Variables can use these structures: `"type": "WeatherForecastDto"`, or `"Weather.WeatherForecastDto"` when two clients have the name.
Exposed parameters use resolved types directly.
Call consumed methods with execute using `Client.Method`; the default node name remains `Method`.
A unique method name works if no ordinary action has that name.

Existing same-kind integrations stay unchanged, including methods and base URL.
Wrong-kind clashes, duplicate methods, unknown types, unsupported placements, model refusals, and new errors prevent saving.
Inspect reports integrations with name, baseUrl, and methods with name, method, url.
Inspect an exposed method's flow with:

```text
oml tree <module.oml> Api/Method
```

Swagger import and other REST settings are outside these spec keys.
Creation does not contact the remote API.

### Platform elements

Verified on Service Studio `11.55.92.65269` in a fresh CrossDevice module. See `tests/platform.json`.

| Element | Keys | Rules |
|---|---|---|
| `roles` | name, description, persistent; other installed properties | Persistent maps to IsPersistent. |
| `siteProperties` | name, type, default, description, multiTenant, secret; other installed properties | Basic type; defaults to Text. Default is an expression. A secret property takes no default (the build refuses one; `spec check` warns): set its value per environment in Service Center. oml prints a secret property's default as `[redacted]` and never stores it. |
| `timers` | name, action, schedule, timeout, priority, description; other installed properties | Action must be a module-owned server action. Timeout maps to TimeoutInMinutes. |
| `processes` | name, launchOn, inputs, flow, detail, onProcessStart, onActivityOpen, onActivityStart, onActivityReady, onActivityClose, onActivitySkip; other installed properties | Launch On names a module entity (Create) or `{ "entity", "event": "Create" | "Update" }`. A callback is a flow array or `{ "locals", "flow" }`. Listed again, an existing process gets the nodes it lacks, updates the listed ones and connects them as listed (other nodes stay; delete removes them). `next` may list several nodes (a Start with `"next": ["A", "B"]`): they run at the same time and may join again; `executeProcess` takes `process` and `args`. |
| Screen `access` | anonymous, registered, roles | Replaces memberships. Flags default false; roles defaults empty. |
| Process node | kind, name, next, onOpen, onReady, onStart, onClose, onSkip, closeOn, startOn; installed properties | Resolves `OutSystems.Model.Processes.Nodes.I<Kind>Node`. Kinds: humanActivity, automaticActivity, decision, wait, conditionalStart, executeProcess, sendEmail (Traditional Web: `email`, `from`, `to`, `cc`, `bcc`, `args`), comment (`text`; no connectors), start, end. Callbacks as for the process; `closeOn` (wait, humanActivity) and `startOn` (conditionalStart) like `launchOn`. |
| Human activity | destination, args, roles, instructions, detail, dueDate | Supplied roles replace Registered. |
| Automatic activity | flow, or action with args | Nested ordinary flow, or a single-call convenience. |
| Decision | condition, true, false | Required Boolean condition and Yes/No targets. |

Roles and site properties are created before logic. Timers and processes follow actions and screens.
Timer defaults are 20 minutes and Normal priority. Prefer actions without inputs; required inputs need valid defaults.
Timer schedules are raw strings:

```json
{ "timers": [{ "name": "NightlyCleanup", "action": "Timer_CleanupOldOrders", "schedule": "WhenPublished", "timeout": 20, "priority": "Normal" }] }
```

`"WhenPublished"` schedules on publish. `""` means unscheduled and reads back null.
`"0,15,30,45 * * * *"` round-trips as five-field cron.
On Service Studio 11.55.92, `"*/15 * * * *"` and `"Every 5 minutes"` also save without errors.
The headless API does not validate scheduler grammar. Verify custom schedules in Service Studio. Timer execution was not tested.

Access uses `AnonymousRole` membership, not `AnonymousAccess`.
On save/reopen, Registered includes all custom module roles. Anonymous also restores Registered.
For an exact custom-role gate, set both flags false:

```json
{ "screens": [{ "name": "ReviewOrder", "access": { "anonymous": false, "registered": false, "roles": ["OrderManager"] } }] }
```

Without access, keep factory defaults.
Role actions `CheckOrderManagerRole`, `GrantOrderManagerRole`, and `RevokeOrderManagerRole` exist immediately after CreateRole.
Owned and referenced role actions resolve through ordinary execute nodes.

Launch On creates mandatory `<Entity>Id`. Do not repeat it in explicit inputs.
Explicit process inputs default optional. Only the generated input can be mandatory with Launch On.
Process Start is implicit unless supplied. Next defaults to the following node, then End.
Start/End names are construction aliases; they have no persisted Name on Service Studio 11.55.92.
Automatic activities reuse their seeded logic Start. Process connectors use `Targets` and decision connectors.
Other kinds and properties use the installed API; refusals become problems.
CrossDevice supports BPT. ReactiveLibrary refuses CreateProcess with "Process objects can't be children of Module objects".

```json
{ "processes": [{ "name": "ApproveOrder", "launchOn": "Order", "detail": "\"Order \" + OrderId",
  "inputs": [{ "name": "Approved", "type": "Boolean", "default": "True" }],
  "flow": [
    { "kind": "humanActivity", "name": "Review", "destination": "ReviewOrder", "args": { "OrderId": "OrderId" }, "roles": ["OrderManager"], "instructions": "Review this order" },
    { "kind": "automaticActivity", "name": "RecordReview", "action": "CleanupOldOrders" },
    { "kind": "decision", "name": "WasApproved", "condition": "Approved", "true": "ApprovedEnd", "false": "RejectedEnd" },
    { "kind": "end", "name": "ApprovedEnd" }, { "kind": "end", "name": "RejectedEnd" }
  ] }] }
```

The example needs Order, ReviewOrder with OrderId, OrderManager, and CleanupOldOrders.
Site property multiTenant true/false maps to Yes/No; omission retains Inherited.
All site properties exist before default binding. The factory sets `IsReadOnly` false.
Read server-side values as `Site.MaxItems`.
Inspect reports platform names and key fields, including generated role actions. Tree reports access and BPT connector endpoints.

### Reactive UI and Mobile UI

| Scope | Keys | Meaning |
|---|---|---|
| Root | `screens`, `blocks` | UI elements in a named flow. |
| Screen/block | name, flow, title, inputs, locals, aggregates, dataActions, actions, widgets, public, description | Flow defaults MainFlow and is created if missing; listed again without `flow`, an existing screen or block of another flow is the one changed. To add parts to an existing one, list it again or use `addParts`. String title is an expression. `public` makes a block usable by other modules. `description` is shown in Service Studio (give every public block and its inputs one). |
| Lifecycle | onInitialize, onReady, onRender, onDestroy; block only: onParametersChanged | Names of actions owned by the screen/block. On an existing screen or block (listed again or `addParts`), an unset handler is set; a creation list reports it in `changed`. Changing a set one in a creation list is refused (use `set`). |
| Block events | events (block), triggerEvent (flow node), events (BlockInstance) | See Block events below. |
| Styling and access | styleSheet, isDefault, access | Raw CSS; true selects the landing screen (Traditional Web: the default Entry of the screen's UI flow, never the module's Default Screen, which its compiler refuses); access uses the platform shape. |
| Layout/scaffold | layout, placeholders, template, entity | See layouts below. |
| Widget | type, name, children, content area arrays | Built-in type or registered descriptor type. |
| Widget property | value, variable, source, style, visible, enabled, mandatory, prompt, text, sourceBlock; any other key | Uses installed setters/properties: any other key sets the model property of that name (its `Set<Key>` setter, else the writable property), so `isDefault` sets `IsDefault`. A key the widget does not have is a problem (`has no settable '<key>'`). Expression properties need OutSystems expressions. |
| Widget attributes | attributes | HTML attributes (Service Studio's Attributes list): `{ "aria-label": "\"Close\"", "role": "\"tab\"", "style": "\"width:\" + Value + \"%\"" }`. Each value is an expression. An existing attribute with the same name gets the new value. |
| Widget event | onClick, onChange, other installed events; args | Action name, screen name, or destination object. Arguments bind by parameter name. `onSort` gives its handler `ClickedColumn`. `events` on a widget (not a BlockInstance): JavaScript events, `{ "onblur": "<action>", "onkeyup": { "action", "args" } }`. |
| BlockInstance | sourceBlock, args, placeholders, events | Source block, input expressions, named placeholder content, event handlers. |
| Label | targetWidget | Name of the input it describes, in the same screen, block or email (`""` clears it; also in `edits.set`). See Edits. |

Data actions and screen actions use the action shape. Data-action outputs replace the seeded Out1.
Data actions also take `fetch` (`atStart` or `onDemand`), `timeout` (seconds) and `onAfterFetch` (a screen action of the same screen or block). See `aggregate-on-demand-detail.jsonc`.
Preparation is refused for Reactive/Mobile. Use aggregates or lifecycle actions.
Explicit layout or widgets replaces starter widgets on newly created elements.
`styleSheet` also works through `edits.set`. `styleSheet` replaces the whole sheet: read the current one with `oml describe <module.oml> <Screen> --css` and edit it (apply warns when a sheet loses more than half or drops selectors). JavaScript flow nodes use the logic keys above.

Built-ins include If, Text, and BlockInstance.
Registered Reactive types include Container, Expression, Input, TextArea, Checkbox, Switch, Dropdown, Button, Link, Form,
Label, Image, Icon, List, ListItem, TableRecords, HeaderCell, RowCell, Popup, and Upload.
Discover available types with:

```powershell
oml spec widget-types
```

Children use the widget or its first content placeholder.
Other array keys name content areas, including `trueBranch`, `falseBranch`, `headerRow`, and `row`.

Widgets whose keys are easy to get wrong (Reactive):

| Widget | Keys | In the app |
|---|---|---|
| Upload | `fileContent` (a Binary Data variable), `fileName` (a Text variable), `onChange` | A `label[data-upload]` with a hidden file input inside: style the label, and make it cover your drop area to make the whole area clickable. There is no `variable` key. |
| Button, Link | `children` | Without children they show the default text "Button" or "link". For an icon-only or dot button give `[{ "type": "Expression", "value": "\"\"" }]` and an `aria-label` attribute (apply warns). |
| Expression | `value` | Reactive ignores Visible on an Expression (apply warns): put it in a Container with `visible`. |
| BlockInstance | `sourceBlock`, `args`, `events`, `placeholders` | No Visible: wrap it in a Container with `visible`. |
| AdvancedHtml (HTML Element) | `tag`, `attributes` | Refuses `svg`, `path`, `circle` and `dialog`. Icons: CSS `mask-image` with a data: URL (or an Icon widget). Dialogs and sheets: a div with the `popover` attribute and `popovertarget` on the opener. |
| Dropdown | `variable`, `list`, `labels`, `values`: `labels` and `values` name the option record, with no aggregate prefix (`"list": "GetStatuses.List", "labels": "Status.Label", "values": "Status.Id"`) | Its options must be a record list (an aggregate, or a list of a static entity or structure); a List of Text cannot name its labels and values. No key for an empty-value or special-list option: add that option to the options list in a data action. |
| Button, Link | `confirmationMessage` (expression), `isDefault` (`true` or `false`) | `confirmationMessage`: the text the user must confirm before On Click runs (describe: `confirm=`). `isDefault`: pressing Enter clicks it (describe: `[default button]`). Traditional Web takes the same keys. No key for an external URL as the target: use an HTML Element (`AdvancedHtml`) with `"tag": "a"` and `attributes.href`. |
| Icon | `icon` (the icon name as plain text, for example `"check"`) | describe: `icon=`. |
| Input | `inputType` (`Password`, `Email`, `Number` or another value of the model's input type, as describe prints `type=`), `prompt` (expression), `maxLength` (number), `mandatory` (expression) | The validation message is not a widget property: assign `<Input>.ValidationMessage` in a client action (see Known model behaviour). |
| Image | `image` (image name), `attributes.width`, `attributes.height` | describe: `image=`. No key for a URL or binary source: the image's source type cannot be set from a spec. Size: the `width` and `height` attributes, or CSS through `style`. |
| Popup | `showPopup` (Boolean expression), `children` | Shows while the expression is True. No title or size property: put the title in its children and size it with CSS (`style`). |
| TableRecords, List | `source` | Paging and sorting belong to the aggregate: `maxRecords` and `startIndex`, and `sorts` with `"dynamic": true` for a sort chosen at run time. For page links add the OutSystems UI `Pagination` block (see Block events). Sorting by header: the table's `onSort` handler, and on each HeaderCell `source` (the table's list) and `sortAttribute` (`Entity.Attribute`). `onScrollEnding` on a List. |
| any | `attributes.style` | Reactive drops CSS custom properties (`--name: value`) from it (apply warns); plain properties such as `width` stay. Put the values in a `data-` attribute and set them with `element.style.setProperty` from a Script. `attributes.id` is refused: the platform sets the id (use `Name.Id`). |

A Reactive screen or block has no JavaScript of its own (a Traditional one has): put the code in a `javaScript` node of a client action (called from `onReady` to run at page start) or in a script (`scripts`, `requiredScripts`).

Text is plain text. Expression properties need quoted expressions for literals:

```json
{ "type": "Container", "style": "\"card\"", "children": [{ "type": "Text", "text": "Orders" }] }
```

For string events, an owned screen action wins over a screen with the same name.
Widget args bind OnClick parameters when onClick is a string; block-instance args bind block inputs.
Object events explicitly select a destination:

```json
{ "type": "Link", "onClick": { "destination": "OrderDetail", "args": { "OrderId": "FetchOrderRecords.List.Current.Order.Id" } },
  "children": [{ "type": "Text", "text": "Open" }] }
```

#### Block events

A block tells its parent that something happened with an event. Reactive and Mobile only.

- `events` on a block: `[{ "name", "mandatory" (default true), "inputs", "description" }]`. Inputs carry data to the parent.
- `triggerEvent` flow node: `{ "kind": "triggerEvent", "event": "<event>", "args": { ... } }`. Only in a client action of the block that owns the event; anywhere else apply refuses it.
- `events` on a BlockInstance: `{ "<event>": "<action>" }` or `{ "<event>": { "action": "<action>", "args": { ... } } }`. The handler is a client action of the screen or block that holds the instance. A handler input with no arg gets the event input of the same name. Args are expressions; they can use the event's inputs. A handler input that is neither in args nor an event input is refused.
- A mandatory event must have a handler on every instance. Apply refuses an instance without one and names the event.
- Existing blocks (`addParts` edit): a new event is added. On a public block it is listed in `breaking` (rule 4). A new mandatory event, or one made mandatory, needs a handler on every instance in this module, or validation refuses the save. Renaming an existing event saves; deleting one needs the user's yes (rule 3).
- `onParametersChanged` on a block names a block action. It runs when the parent changes an input of the block, not on the first render: also call the action from `onReady`.

```json
{ "blocks": [{ "name": "Picker", "inputs": [{ "name": "ItemId", "type": "Integer" }],
    "events": [{ "name": "OnSelect", "inputs": [{ "name": "Id", "type": "Integer", "mandatory": true }] }],
    "actions": [{ "name": "Select", "flow": [{ "kind": "triggerEvent", "event": "OnSelect", "args": { "Id": "ItemId" } }] }],
    "widgets": [{ "type": "Button", "onClick": "Select", "children": [{ "type": "Text", "text": "Pick" }] }] }],
  "screens": [{ "name": "Home", "locals": [{ "name": "Picked", "type": "Integer" }],
    "actions": [{ "name": "PickedItem", "inputs": [{ "name": "Id", "type": "Integer" }], "flow": [{ "kind": "assign", "assign": { "Picked": "Id" } }] }],
    "widgets": [{ "type": "BlockInstance", "sourceBlock": "Picker", "args": { "ItemId": "7" }, "events": { "OnSelect": "PickedItem" } }] }] }
```

Re-run `SetX` when input `Status` changes. `SetX` can hold an `assign` (as here) or a `javaScript` node. For an existing block, list it again with the new action and handler, or use `addParts`:

```json
{ "blocks": [{ "name": "StatusBadge", "inputs": [{ "name": "Status", "type": "Text" }], "locals": [{ "name": "Css", "type": "Text" }],
    "onReady": "SetX", "onParametersChanged": "SetX",
    "actions": [{ "name": "SetX", "flow": [{ "kind": "assign", "assign": { "Css": "If(Status = \"Done\", \"badge-green\", \"badge-grey\")" } }] }],
    "widgets": [{ "type": "Container", "style": "Css", "children": [{ "type": "Expression", "value": "Status" }] }] }] }
```

Events of referenced blocks work the same way. The OutSystems UI `Pagination` block has the event `OnNavigate` with input `NewStartIndex`:
`{ "type": "BlockInstance", "sourceBlock": "OutSystemsUI.Pagination", "args": { "StartIndex": "StartIndex", "MaxRecords": "PageSize", "TotalCount": "LongIntegerToInteger(FetchCustomers.Count)" }, "events": { "OnNavigate": "GoToPage" } }`
with a screen action `GoToPage` (input `NewStartIndex`, Integer) that assigns `StartIndex` and refreshes the aggregate. oml's tests do not cover OutSystems UI. To read the block's inputs and events, describe it in the producer module file (`oml describe OutSystemsUI.oml Pagination`); `describe` of a referenced block in the consumer is not supported. `describe` shows events, `trigger` lines and `event` handlers on instances. See `recipes/block-popup-event.jsonc`.

#### Known model behaviour (Reactive)

Checked while building the recipes in `skill/recipes/`. Follow these to avoid failed applies and warnings:
- Form validation: in a client action, an `assign` node can set `<Input>.Valid` to `False` and `<Input>.ValidationMessage` to a text. The input then shows the message. `<Form>.Valid` is `False` when any input in the form is invalid. `<Form>.Valid` is read-only: assigning it is a model error. oml leaves a Button's On Click Built-in Validations at Yes (the default), so empty mandatory inputs and values of the wrong type are marked before the action runs. See `form-with-validation.jsonc`.
- `GetExceptionMessage()` does not exist. In an exception handler, read `<HandlerName>.ExceptionMessage`.
- `List`/`ListItem` can fail with "On Click must be set" on the seeded `rightActions`. Use `TableRecords` for simple lists.
- An aggregate accepts `startIndex` together with `maxRecords` for paging.
- A role creates `Check<Role>Role`, which takes `UserId` and returns `HasRole`.
- Calling entity CRUD actions from a client action gives a security warning. Call a server action that calls them.
- Comparing a Long Integer with an entity identifier gives a warning. Convert with `LongIntegerToIdentifier`.

### Traditional Web UI

WebResponsive and WebResponsiveLibrary use the same screens and blocks keys in WebFlows.
Inputs, locals, server-side screen actions, block instances, layouts, access, and placeholders use the same shapes.

| Key or widget | Traditional Web behavior |
|---|---|
| `preparation` | Array of ordinary flow nodes. Use aggregate nodes to fetch data. |
| `aggregates`, `dataActions`, lifecycle keys | Refused. Use Preparation and server-side actions. |
| `template` | list/detail scaffolding is refused. Use explicit widgets. |
| `source` | SourceRecordList for tables/lists; SourceRecord for record widgets. |
| TableRecords `headerRow`, `row` | Fill existing HeaderRow/DataRow with HeaderCell/RowCell mapped to Web cells. |
| Form / EditRecord | Form aliases IEditRecordWidget; no IFormWidget on Service Studio 11.55.92. Use rows with cells. |
| Button | Text children become its label expression. Other child types are refused. Use label for an expression. |
| Image | `image` (an image of the module), or `imageType` External with `url`, or Database with `entityIdentifier` and `filename`; `width`, `height`. |
| ListBox | `source` (a record list), `sourceAttribute` and `selectionAttribute` named as Service Studio shows them (`Customer.Name`, a Boolean `Customer.IsActive`), `selectionMode`. |
| Label | `value` (an expression; no children) and `targetWidget` (an input of the same screen). |
| EditableTable | `source`, `showHeader`, `lineCount`; `headerCells` and `bodyCells` hold `EditableTableCell` widgets, whose `children` are the cell content. |
| Upload | Service Studio's Upload (model name InputFilename). It binds no variable: read `<Upload>.Content`, `.FileName` and `.Type` in the screen action. |
| Text | Plain text. |
| `styleClasses` | Plain CSS classes. |
| `style` | Plain classes or a quoted literal; maps to StyleClasses, not a dynamic expression. |

Other widget properties use installed setters/properties. Events and args keep action-first, screen-second lookup.
Verified on Service Studio 11.55.92: Container, Expression, Text, Input, Button, Link, If, TableRecords,
ListRecords, EditRecord, and BlockInstance; on 11.55.97: Image, ListBox, Label, EditableTable and Upload. Those five have no public
model type: oml makes them with Service Studio's own classes, and sets an element they name (image, attribute) from the values the
properties panel offers; a wrong name lists those values.
Widget interfaces resolve under `OutSystems.Model.UI.Web.Widgets`:

```powershell
oml spec model-types "OutSystems.Model.UI.Web.Widgets.I*"
```

```json
{ "screens": [{ "name": "Orders",
  "preparation": [{ "kind": "aggregate", "name": "FetchOrders", "sources": ["Order"] }],
  "widgets": [{ "type": "TableRecords", "source": "FetchOrders.List",
    "headerRow": [{ "type": "HeaderCell", "children": [{ "type": "Text", "text": "Total" }] }],
    "row": [{ "type": "RowCell", "children": [{ "type": "Expression", "value": "FetchOrders.List.Current.Order.Total" }] }] }] }] }
```

Form content shape:

```json
{ "type": "Form", "rows": [{ "type": "Row", "cells": [{ "type": "Cell", "children": [{ "type": "Text", "text": "Details" }] }] }] }
```

A fresh WebResponsive regression module saved and reopened with zero errors, including no theme/grid errors.
Existing theme errors still use baseline comparison. New errors are never ignored.
Inspect lists Web screens. Tree shows Preparation connectors, CRUD and event targets, blocks, and argument references.

### Layouts and scaffolding

| Key | Meaning |
|---|---|
| `layout` | Block name in this module or its references. |
| `layoutArgs` | The layout block's inputs: `{ "AppName": "\"Northwind\"", "HasAside": "True" }` (expressions, as block `args`). |
| `widgets` | Fills MainContent when a layout is selected. |
| `title` | Widget array fills Title; string sets the screen title expression. |
| `placeholders` | Dictionary of actual placeholder names to widget arrays. Overrides convenience aliases. |
| `template` | list or detail; requires entity. |
| `entity` | Existing entity, or one created in the same spec. |

Unknown layout blocks or placeholders prevent saving.
BlockInstance also accepts placeholders. The CLI sets SourceBlock before filling PlaceholdersContent.

```json
{ "screens": [
  { "name": "Orders", "template": "list", "entity": "Order", "layout": "LayoutTopMenu",
    "title": [{ "type": "Text", "text": "Orders" }],
    "placeholders": { "Actions": [{ "type": "Text", "text": "Order management" }] } },
  { "name": "OrderDetail", "template": "detail", "entity": "Order", "layout": "LayoutTopMenu" }
] }
```

| Template | Generated elements |
|---|---|
| list | `Fetch<Entity>Records`, table with every attribute except the identifier, empty state, link from the first column to the first requested detail screen for that entity. |
| detail | Optional `<Entity>Id` input, single-record filtered aggregate, labels and mandatory inputs, Checkbox for Boolean, Save calling `CreateOrUpdate<Entity>`. |

Save navigates to the first requested list screen for the entity; otherwise it ends.
Explicit inputs, aggregates, actions, widgets, and title replace generated values, including empty arrays.
Generated titles fill Title. Use placeholders for layouts with other names.
Existing screens are reused and never regenerated.

Themed modules or UI flows use `table`, `card`, and `btn btn-primary` classes. Templates also validate without a theme.
They do not install OutSystemsUI or create its CSS.
Binary Data displays `(binary data)`; editing needs explicit widgets such as Upload.
Relationships use Dropdown and a lookup aggregate. Labels use the first Text attribute, or the identifier if none exists.
Add authorization, form validation, and error handling. Publish and test in the target environment.

For OutSystemsUI, export your own Reactive module with the needed layouts, transitive references, and a configured theme.
Use it as the apply source or clone it with a template.
The shorthand `new --template <export.oml>` still needs the output path shown in usage.
The CLI cannot download OutSystemsUI, authenticate an IPP-protected export, or invent producer signatures.

Service Studio 11.55.92.65269 template availability is installation-specific:

| Source | Status on the checked installation |
|---|---|
| `%LOCALAPPDATA%\\OutSystems`, `%APPDATA%\\OutSystems`, installation folders | No Reactive template or OutSystemsUI module. No .oap or .osp bundles. |
| `TemplateService.dat` | Loadable Service module referencing System; cloning and renaming verified. |
| `TutorialResources\\NoLockIn.oml` | Traditional Web ContactManager sample; references System, HTTPRequestHandler, Text. |
| `Templates.dat` | Protected system module; refuses with "System modules cannot be loaded". |

Discovery reads private scratch copies. Bundle discovery does not make the contained module directly usable.
The scaffold fixture verifies a local layout on bare CrossDevice. The self-test verifies a referenced layout and themed classes after reopening.

### Edits

Edits run after creation in list order. Expression writes run after edits; expressions must use final names. Each problem prevents the final staged save. The examples assume the elements they name exist.

Existing means present in the source module before this spec started. Elements created in this spec remain editable and deletable, including after the internal data-model reload.
The production rules (rules.md) hold for every edit, found by key when the build ends. Refused (rule 2): deleting an existing entity or attribute, renaming an attribute (also through Name), changing an attribute's `DataType`. Needs the user's yes (`needsApproval`, then `--user-approved`): deleting any other existing element (rule 3); a shorter `Length`, fewer `Decimals`, `IsMandatory` true or a changed `IsAutoNumber` on an entity attribute, a new `IdentifierAttribute` or `IsMultiTenant` (rule 5); SQL that changes data (rule 6). Free: renames of other elements (a public one is listed in `breaking`), structure attributes, other settings, flow nodes, widgets and local variables.

| Operation | Keys | Behavior |
|---|---|---|
| `insertNodes` | action, after, connector, flow, ifMissing | Insert a nonempty flow at an outgoing connector. Final implicit next inherits the old successor. `"ifMissing": true` skips the insert when the flow is already there (each named node exists; each unnamed `refreshData` has a refresh of its data source): use it in a patch that runs again on every sync. |
| `replaceNode` | element, node | Change one flow node to `node` (one node spec, as in a flow list) in the same place: one connector in, one out; same kind and name: in place, key kept; else built again. Use it to update an existing node `set` cannot reach (an Assign's values). When the new node equals the old one (links included), apply keeps it, so the edit can run on every sync. |
| `addExceptionHandler` | action, flow | Add a separate handler entry and path. Flow must start with exceptionHandler. |
| `addWidgets` | screen, parent, area, index, widgets | Append by default. Parent is relative to screen/block; area defaults children. Index is zero-based. Without `parent`: a block's first Placeholder, else the screen's root (outside its layout block); name the layout's placeholder, such as `parent: "Layout/MainContent"`, to add inside it. |
| `replaceWidgets` | at, area, widgets | Replaces all widgets inside the element at `at` (a screen, block, email, widget or placeholder path); that element stays. At a screen, that removes its layout block instance too (a warning says so): use the layout's placeholder path to keep the layout. Same widget spec as creation. Area as in addWidgets. |
| `addParts` | screen, inputs, locals, aggregates, dataActions, actions, lifecycle keys; other supported screen parts | Adds through the shared screen builder. Names must be free. Block `events` follow the existing-block rule in Block events. |
| `addVariables` | action, inputs, outputs, locals | Adds variables; names must be free. |
| `setAccess` | screen, anonymous, registered, roles | Replaces access memberships. Omitted flags false, roles empty. |
| `set` | element, properties | Property map uses interface-first reflection, expression setters, and reference lookup. On an aggregate or data action: `maxRecords`, `startIndex` (number or expression), `fetch`, `onAfterFetch` (a screen action name). A text property takes `{"find": "...", "replace": "..."}` to change one exact part of a long expression; the find must match once (else refused with the count). |
| `rename` | element, to | Renames any element except an existing attribute (rule 2). Refuses occupied names and model renaming. Use instead of setting Name. |
| `delete` | element | See deletion rules below. |
| `addToAggregate` | aggregate, sources, joins, filters, sorts, groupBy, aggregates, calculated, group keys | Adds parts to an existing aggregate with the query keys. |
| `setArgs` | element, args | Sets arguments of a call, navigation or other node by parameter name. A number or true/false is used as the expression. |
| `repoint` | element, action | Makes an existing Execute node call another action (`Name` or `Module.Name`). The node keeps its place, name and key, so `Node.Output` readers stay. Arguments are set again by parameter name; an argument with no input of that name, or a mandatory input without one, is refused. Already calling it: no change. |
| `rewrite` | element, from, to | Replaces the identifier path `from` (`Session.UserName`) with the expression `to` in every expression under `element` (both sides of an assign); string literals and other paths stay. |
| `connect` | element, to, connector | Process nodes: where `element` (`Start` too) goes next; `to` is a node, `End`, or a list for parallel branches; a Decision names its exit with connector true or false. insertNodes after a node with several next nodes takes `branch` (the next node to insert before). insertNodes ("action": the process), replaceNode and delete work on process nodes too and keep the flow connected. |

For If or For Each insertion, connector is required: true, false, cycle, or next (alias sequence), as supported. Explicit targets can name existing or inserted nodes. End and Raise Exception terminate normally. Widget area can be children, trueBranch, falseBranch, row, or headerRow; indexed insertion keeps list order. Absent parent means the screen/block root; for plugin widgets, children uses the first placeholder.

```json
{ "edits": [
  { "op": "addVariables", "action": "CreateOrderFor", "locals": [{ "name": "AuditTotal", "type": "Decimal" }] },
  { "op": "insertNodes", "action": "CreateOrderFor", "after": "Prepare",
    "flow": [{ "kind": "assign", "name": "Audit", "assign": { "AuditTotal": "Total" } }] },
  { "op": "addParts", "screen": "Orders", "locals": [{ "name": "Caption", "default": "\"Ready\"" }],
    "actions": [{ "name": "RefreshCaption", "flow": [] }] },
  { "op": "addWidgets", "screen": "Orders", "parent": "Header", "area": "children", "index": 1,
    "widgets": [{ "type": "Expression", "name": "CaptionText", "value": "Caption" }] },
  { "op": "setAccess", "screen": "Orders", "roles": ["OrderManager"] },
  { "op": "set", "element": "Orders/CaptionText", "properties": { "value": "\"Orders: \" + GetOrders.Count" } },
  { "op": "rename", "element": "CreateOrderFor/Audit", "to": "RememberTotal" },
  { "op": "delete", "element": "CreateOrderFor/RememberTotal" }
] }
```

`replaceWidgets` keeps the element at `at` (its name, style and events) and replaces every widget inside it. Use it to restyle or rebuild part of an existing screen without a rebuild; a deeper `at` replaces less. A layout placeholder's path has its name, for example `ContactForm/MainContent` (copy it from `oml tree`). The report's `changed` lists `widgets of <at>`. When the new widgets equal the ones there, apply keeps them (`existing`: `widgets of <at> (already as in the spec)`), so a library synced every cycle shows only real changes in `review`.
It is refused, before anything changes, when a removed widget is used outside the replaced part, for example `NameInput.Valid` in a screen action; the problem names each widget and where it is used. An expression finds a widget by name, so a new widget with the same name keeps that usage working: keep the name in `widgets`, or change the usage first. The new widget must be the same kind (an Input stays an Input): `NameInput.Valid` would mean something else, so a used name given to another kind is refused ("NameInput was an Input, now a Container"). Other references to a removed widget point at the widget itself and are always refused, for example a Label's target widget: first point the Label at another widget.
A Label takes `"targetWidget": "<widget name>"` (`""` clears it), the input it describes, in a widget spec and in `set` (`{ "op": "set", "element": "Home/NameLabel", "properties": { "targetWidget": "NameInput" } }`). The name is looked up in the same screen, block or email, after all its widgets exist. `describe` and `tree` show it. When replaceWidgets removes a Label with a target and no new Label names that target, `warnings` says so.

```json
{ "edits": [
  { "op": "replaceWidgets", "at": "ContactForm/ContactFormBody", "widgets": [
    { "type": "Container", "style": "\"columns2\"", "children": [
      { "type": "Input", "name": "NameInput", "variable": "NewContact.Name", "mandatory": "True" },
      { "type": "Input", "name": "EmailInput", "variable": "NewContact.Email", "inputType": "Email" } ] },
    { "type": "Button", "onClick": "Save", "style": "\"btn btn-primary\"", "children": [{ "type": "Text", "text": "Save" }] } ] }
] }
```

Change aggregate parts with `set` on their tree paths: Filter `condition`, AttributeSort `attribute` or `sortDirection`
(Ascending, Descending), JoinCondition `condition` or `joinType` (Inner, Left, Full), CalculatedAttribute `value`.
Remove them with `delete`. Parts added by `addToAggregate` exist only at the end of the apply; change them in a later apply.
Group-level parts sit under a second CombineSources (for example `Q/CombineSources1/Filter[0]`); copy the path from `oml tree`.
Deleting a filter, sort or group of a grouped aggregate can drop its source; oml refuses such a delete (the model
removes the source without a validation error). A delete of internal structure (AddSource, CombineSources) is refused,
and a delete the model fails on is a problem. Do these in Service Studio. A table column is one delete: a `HeaderCell` takes its `RowCell` (and the reverse); `changed` names both. Indexes after an inserted or removed widget shift: a later edit of the same spec by a path that now names another widget is refused with the widget's new path.

```json
{ "edits": [
  { "op": "addToAggregate", "aggregate": "GetOrderTotals/Totals", "filters": ["Order.Total > 0"],
    "sorts": [{ "attribute": "Order.PlacedOn", "descending": true }] },
  { "op": "set", "element": "GetOrderTotals/Totals/Orders/JoinCondition[0]", "properties": { "joinType": "Left" } },
  { "op": "setArgs", "element": "LoadReport/GetOrderTotals", "args": { "Year": "Year(CurrDate())" } },
  { "op": "repoint", "element": "SaveCustomer/CreateCustomer", "action": "Old.Customer_Create" }
] }
```

Paths use slash-separated scopes: `Action/Node`, `Screen/Widget`, `Screen/ScreenAction/Node`, or `Flow/Screen/...`.
Each segment searches breadth-first within its parent. From the module, this module's own top-level element wins;
when it does not hold the rest of the path, the path fails (it does not fall through to a deeper or referenced element).
`Kind:Name` (`Screen:Orders`) and `Module.Name` qualify a name. An ambiguous path is refused with an exact path for
every candidate; copy one. At the end of a path, directly under an action, an input or output parameter wins over a flow node
of the same name (`Pick/Response` is the parameter); write `Pick/Assign:Response` for the node. Edits refuse elements of referenced modules. Tree accepts the same paths. See `oml doc commands#element-paths`.
Unnamed elements use `Kind[index]`, indexed from zero among siblings of that kind. An unnamed Refresh Data node also answers to `refresh <DataSource>`, as `describe` prints it (`Home/LoadAll/refresh GetOrders`); `describe` adds `[path ...]` when that form is not unique.
For example: `Orders/Header/Button[0]/Text[0]`. Copy the emitted path; indexes can change after edits. Flow nodes and action or instance arguments have a fixed order on every load.
Labels persist where supported. Raise Exception on Service Studio 11.55.92 needs an index path after reopening. `replaceNode` on a node of the same kind and name changes it where it is: it keeps its key, so what reads its outputs stays valid. The keys you give are set, others stay; `assign` replaces all rows; `next`, `true`, `false` and `cycle` reconnect it. Another kind or name, another called action, and aggregates and SQL nodes are built again (one connector in, one out; a Switch branch counts). `next: "End"` means the End reached from that place: the main path's, or the handler's inside a handler. The model stores no names on End nodes: after a save they are all `End`, and `insertNodes` with `ifMissing` ignores them. Every applied edit is listed in `changed`.

### Generic model operations

For a change no other key makes. `add`, `remove`, `move` and `set` (with `type`) reach any Model API object by type
and member name, checked against the installed Service Studio. Look up a type's members with `oml spec model-types <Type>`.
Prefer a named key when one exists (`entities`, `screens`, `addVariables`, ...): it fills in what a new element needs.

| Op | Keys | What it does |
|---|---|---|
| `add` | `parent` (path; default the module), `type`, `name`, `properties`, `args`, `factory`, `first`/`last`/`before`/`after` | Makes a `type` with the parent's `Create*` method, names it, sets `properties`, places it. `args`: the method's other parameters by name. |
| `set` | `element`, `type`, `properties` | As in Edits; with `type`, the element must be that type and `oml spec check` checks every key and value. |
| `remove` | `element` | Removes an element, as `delete` does: an existing entity or attribute is refused, any other existing element needs the user's yes. |
| `move` | `element`, `first`/`last`/`before`/`after`, or `index` (a widget) | Changes the order of attributes, parameters, widgets or records. Existing elements may move. |

Values: `true`/`false`, numbers, text, an enum value by name (`"Ignore"`), a type (`"Text"`, `"Order Identifier"`),
an element by name, or `{ "element": "<path>" }` for an element without a name of its own.

```json
{ "edits": [
  { "op": "add", "parent": "Customer", "type": "IEntityAttribute", "name": "Code", "first": true,
    "properties": { "DataType": "Text", "Length": 10 } },
  { "op": "move", "element": "Customer/Email", "after": "Name" },
  { "op": "add", "type": "IClientEntity", "name": "LocalNote" },
  { "op": "set", "element": "Orders/NewOrderLink", "properties": { "onClick": "NewOrder" } }
] }
```

The production rules hold for every operation, as for edits: rule 2 refuses, rules 3, 5 and 6 need the user's yes,
a public signature change is listed in `breaking`. After the build, apply also runs the security check of `oml review`:
rule 7 risks and a unique index on an existing entity are warnings.
An element made with `add` gets only what the factory gives it: a new entity has no `Id` (use `entities`), a static
record has no values (use `staticEntities`). Validation then names what is missing.

Widget events: `set` with `onClick` (or another event) points an existing widget at a screen action of its screen or
block, or at a screen; `{ "destination": ..., "args": { ... } }` also sets arguments.

### Deletion

Existing entities of every kind and their attributes are never deleted (rule 2), also as part of a deleted parent, with any flag or setting. The user does it by hand in Service Studio.
Any other existing element (actions, screens, blocks, structures and their attributes, static records, parameters, events, roles, exceptions, site properties, timers, REST methods, processes) is deleted only with the user's yes: apply stops with `needsApproval` (`kind: "delete"`); ask, then run the same apply with `--user-approved` and a new staged path. `autoApprove.deletes` in the project profile saves without the flag. The saved report lists each one in `approved`.

For entities and attributes created in the same spec:

- Identifier attributes cannot be deleted alone. `allowDataLoss` is no longer needed.
- Referenced-module data cannot be deleted.
- Data deletions run in edit order after expression binding.
- The reference graph checks aggregates, SQL, variable/parameter/attribute types, foreign keys, widgets, and generated CRUD calls. Any usage refuses deletion and lists consumer paths. Remove or change consumers explicitly first.
- Attribute checks also cover whole-row queries and CRUD calls on the owning entity.
- Public/static data deletion emits warnings.

A flow node is reconnected only with exactly one incoming and one outgoing connector. A comment arrow is a note, not flow: an arrow that points at the deleted node goes with it (the report has a warning), and other arrows stay. The delete of a node with outputs (aggregate, SQL, action call) is refused while an expression in the same action, per-field record mappings included, still reads `Node.`; the refusal lists each reader. A node without outputs (Assign, If, Switch, Raise exception, Refresh, End) is not checked. Set those expressions first: `set` before `delete` in one edits list works. Branches, junctions, and Start/End deletion are refused. Widgets and local variables can be removed from existing actions and screens.

### Copy, translations, resources, and folders

These keys use the installed typed API. A relative file path means a file in the spec's folder when one exists, else in the CLI working folder; an absolute path is allowed. The example's `assets/...` paths are next to the spec.
Copy runs after explicit reference imports and before data and logic creation. Resources and themes also exist before widgets are built.
Locales, translation imports, translation writes, and folders run after logic and edits, in that order.

```json
{
  "copy": [{ "from": "Source.oml", "elements": ["CheckInput", "MainFlow/Welcome"], "into": "MainFlow" }],
  "locales": ["ka-GE", "en-US"],
  "translate": [{ "locale": "ka-GE", "text": "MandatoryInput", "translation": "Required value" }],
  "images": [{ "name": "Logo", "file": "assets/logo.svg" }],
  "scripts": [{ "name": "Helper", "file": "assets/helper.js" }],
  "themes": [{ "name": "AppTheme", "styleSheet": ".title { color: navy; }" }],
  "resources": [{ "name": "Payload", "file": "assets/payload.json", "public": false }],
  "folders": [{ "name": "Validation", "area": "serverActions", "elements": ["CheckInput"] }],
  "screens": [{ "name": "Home", "requiredScripts": ["Helper"], "widgets": [{ "type": "Image", "image": "Logo" }] }]
}
```

| Key | Behavior and limits |
|---|---|
| `copy` | `from` is a read-only source module. `elements` uses the same paths as `tree`. An entity is refused (rule 2: the paste is a new, empty table); reference it with `references` instead. Paste uses `Serialize` and `DeserializeInto`. Module elements paste into the module. Screens and blocks paste into `into`, default `MainFlow`; a missing flow is created. The `created` report lists pasted names. Clashes, missing pasted elements, and new producer signatures are problems and prevent saving. Add dependencies explicitly with `references`. Clipboard IPP checks remain active. |
| `locales` | Culture names map to the installed `Culture` enum (`ka-GE` maps to `KA_GE`). Unknown values are problems. Existing locales are reused. |
| `translate` | Calls `CreateOrUpdateTranslation` on the module. `text` is the API resource ID, such as `MandatoryInput`; it is not a widget path or a search for displayed text. Creates the locale if needed. Values survive save/reopen and appear under `inspect.content.translations`. |
| `translations` | `{ "import": "ModuleLanguage.ka-GE.resX" }` calls `LoadTextResources`. Refusals prevent saving. On 11.55.92 the headless host refuses ResX format detection, so file round trips are unavailable. Use `translate` for module resource IDs. |
| `images` | `name`, `file`, optional `public` (false), `localized` (Traditional Web: `{ "pt-PT": "logo-pt.png" }`, the image for each locale; the locale is added when missing). Uses `CreateImage`. SVG and PNG were verified; the API also lists Jpg, Gif, and Ico. Invalid files are problems. Image widgets can reference the image in the same spec. |
| `scripts` | `name`, `file`, optional `public` (false). Sets `JavaScript` to the file text. Screens and blocks accept `requiredScripts`, an array of script names. |
| `themes` | `name`, optional `styleSheet` and `baseTheme`. `styleSheet` is CSS text, an existing file path, or `{ "file": ... }`; a value that looks like a path (`theme.css`, `css/app.css`) but names no file is refused. A new theme without `styleSheet` starts empty. On a theme made with Theme Editor, the model keeps the Theme Editor part (its banner and `:root` block, first in `describe --css`) apart: `styleSheet` replaces only the rest. A `styleSheet` copied from `describe --css` may start with that part; apply drops it there, so it is never there twice. A text that differs only in line endings is not a change. Creates a Web theme in Traditional Web modules, otherwise a Mobile theme. Does not select the module default theme. |
| `resources` | `name`, `file`, optional `public` (false). Stores the exact file bytes. |
| `folders` | `name`, `area`, `elements` paths. Reuses folders with the same area and name. Moves elements by their typed `Folder` property. `entities` is an alias for `ServerEntities`. Other areas match installed `ESpaceTreeFolder` names without case sensitivity: `serverActions`, `clientActions`, `serviceActions`, `structures`, `images`, `resources`, `scripts`, `themes`, `siteProperties`, `timers`, `roles`, `processes`, and others listed by `oml spec model-types ESpaceTreeFolder`. Rejects elements outside the requested area. |

Image, script and resource creation lists reuse existing names without updating their content. An existing theme takes a different `styleSheet` and `baseTheme` (UI); the report's `changed` lists `styleSheet of theme <name>` and `baseTheme of theme <name>`. Left out, they keep the theme's values. A module has no style sheet of its own: put module-wide CSS in a theme.
`inspect.content` lists content, locales, module translations, and folder entries. `tree` shows `folder`, `requiredScripts`, and image `ref` values.

Export text resources with:

```text
oml translations export App.oml translations.xlsx --format Excel
oml translations export App.oml translations-resx --format ResX
```

The installed enum supports `Excel` and `ResX`; `xlsx` is an alias for `Excel`. Default is Excel, or ResX for a `.resx` output name.
The API takes an output folder for both formats. The CLI stages that folder, then writes the Excel file to the requested path, or moves the ResX folder to that path.
Existing outputs are refused. Model failures return `exported: false`, `problems`, and exit 1. Failed export does not create the requested output.
On 11.55.92 the ResX writer throws `NotImplementedException` and the API wraps it in `AbortCommandException`. Excel export also refuses in the headless host.
Export and import are exposed for builds that implement them. A file round trip was not possible on 11.55.92; direct translation storage was verified instead.
A failed ResX writer can leave locked files in the scratch folder until the CLI exits. Cleanup problems include that folder path.
