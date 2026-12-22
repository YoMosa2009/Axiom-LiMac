"""Writes one saved chat into a data folder, to check a build for users, which has no test hooks."""
import json, sys
from pathlib import Path

folder = Path(sys.argv[1]) / "ChatHistory"
folder.mkdir(parents=True, exist_ok=True)
now = "2026-12-21T12:00:00"
text = "Saved reply with **bold**, `code` and $x^2$.\n\n```csharp\nConsole.WriteLine(\"Hello\");\n```"
messages = [{"Role": "user", "Content": "Saved question", "Timestamp": now}, {"Role": "assistant", "Content": text, "Timestamp": now, "ModelLabel": "Edios 1.5"}]
(folder / "chat_1.json").write_text(json.dumps({"Id": 1, "Name": "Saved chat", "Messages": messages, "UpdatedAt": now}), encoding="utf-8")
(folder / "chats_index.json").write_text(json.dumps([{"Id": 1, "Name": "Saved chat", "UpdatedAt": now}]), encoding="utf-8")
