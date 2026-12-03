"""A spec for a big module, for tests/bench/speed.ps1: N entities, structures, server actions and screens.

    python gen-big-spec.py <N> <out.json>

Made of plain keys the spec always takes (entities with seven attributes, a server action with a flow, a screen with
an aggregate, an action, a table and an input), so any oml 2.x applies it to a blank module. No user module is used.
"""
import json
import sys

n = int(sys.argv[1]) if len(sys.argv) > 1 else 60
out = sys.argv[2] if len(sys.argv) > 2 else "big.json"
entities, structures, actions, screens = [], [], [], []
for i in range(n):
    entities.append({"name": f"Ent{i}", "description": f"Entity number {i}.", "attributes": [
        {"name": "Name", "length": 100, "mandatory": True}, {"name": "Code", "length": 20},
        {"name": "Amount", "type": "Decimal", "length": 18, "decimals": 2}, {"name": "Active", "type": "Boolean"},
        {"name": "Note", "length": 250}, {"name": "Created", "type": "DateTime"},
        {"name": f"Ref{i}Id", "type": f"Ent{i - 1} Identifier" if i > 0 else "Integer"}]})
    structures.append({"name": f"Str{i}", "attributes": [{"name": "A", "type": "Text"}, {"name": "B", "type": "Integer"}]})
    actions.append({"name": f"Act{i}",
                    "inputs": [{"name": "Id", "type": f"Ent{i} Identifier", "mandatory": True}, {"name": "Amount", "type": "Decimal"}],
                    "outputs": [{"name": "Out", "type": "Decimal"}], "locals": [{"name": "Rec", "type": f"Ent{i}"}],
                    "flow": [{"kind": "if", "name": "Valid", "condition": "Amount >= 0", "true": "Prep", "false": "Bad"},
                             {"kind": "assign", "name": "Prep", "assign": {"Rec.Amount": "Amount", "Rec.Name": "\"x\""}},
                             {"kind": "execute", "action": f"CreateOrUpdateEnt{i}", "args": {"Source": "Rec"}},
                             {"kind": "assign", "name": "SetOut", "assign": {"Out": "Amount * 2"}, "next": "End"},
                             {"kind": "raiseException", "name": "Bad", "exception": "BigError", "message": "\"bad\""}]})
    screens.append({"name": f"Scr{i}", "title": f"\"Screen {i}\"", "inputs": [{"name": "Id", "type": f"Ent{i} Identifier"}],
                    "locals": [{"name": "Amt", "type": "Decimal", "default": "0"}],
                    "aggregates": [{"name": "GetAll", "sources": [f"Ent{i}"], "maxRecords": 50}],
                    "actions": [{"name": "Save", "flow": [{"kind": "execute", "action": f"Act{i}", "args": {"Id": "Id", "Amount": "Amt"}}]}],
                    "widgets": [
                        {"type": "Container", "name": "Header", "style": "\"card\"", "children": [
                            {"type": "Expression", "name": "Cnt", "value": "\"N: \" + GetAll.Count"},
                            {"type": "Input", "name": "AmtInput", "variable": "Amt"},
                            {"type": "Button", "name": "SaveButton", "onClick": "Save", "children": [{"type": "Text", "text": "Save"}]}]},
                        {"type": "TableRecords", "name": "T", "source": "GetAll.List",
                         "headerRow": [{"type": "HeaderCell", "children": [{"type": "Text", "text": "Amount"}]}],
                         "row": [{"type": "RowCell", "children": [{"type": "Expression", "value": f"GetAll.List.Current.Ent{i}.Amount"}]}]}]})
with open(out, "w", encoding="utf-8") as f:
    json.dump({"exceptions": ["BigError"], "entities": entities, "structures": structures, "serverActions": actions, "screens": screens}, f)
