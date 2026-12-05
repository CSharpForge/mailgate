"""Run: MAILGATE_URL=https://mail.example.com/ MAILGATE_KEY=... python3 example.py recipient@example.com"""
import os
import sys

from mailgate import Mailgate

mail = Mailgate(os.environ["MAILGATE_URL"], os.environ["MAILGATE_KEY"])

result = mail.send(
    to=sys.argv[1] if len(sys.argv) > 1 else "someone@example.com",
    subject="Hello from Python",
    text_body="This message went through mailgate.",
)
print(result)

if result["kind"] == "accepted":
    print(mail.status(result["id"]))
