"""Copies the plan-making prompts from RequirementsPrompts.cs to prompts/. Run it after the C# prompts change."""
import re
from pathlib import Path

HERE = Path(__file__).resolve().parent
SOURCE = HERE.parent / "Assets" / "_Project" / "Runtime" / "Procedures" / "RequirementsPrompts.cs"
NAMES = {"DecomposeActions": "decompose_actions", "GenerateActionRequirements": "generate_action_requirements"}


def from_csharp():
    source = SOURCE.read_text(encoding="utf-8-sig").replace("\r\n", "\n")
    found = {}
    for const, name in NAMES.items():
        match = re.search(r'public const string ' + const + r' = @"((?:[^"]|"")*)";', source)
        if not match:
            raise SystemExit("Not found in RequirementsPrompts.cs: " + const)
        found[name] = match.group(1).replace('""', '"')
    return found


if __name__ == "__main__":
    (HERE / "prompts").mkdir(exist_ok=True)
    for name, text in from_csharp().items():
        (HERE / "prompts" / (name + ".txt")).write_text(text, encoding="utf-8", newline="\n")
        print(name, len(text))
