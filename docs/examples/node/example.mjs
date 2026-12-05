// Run: MAILGATE_URL=https://mail.example.com/ MAILGATE_KEY=... node example.mjs recipient@example.com
import { createMailgate } from './mailgate.mjs';

const mail = createMailgate({ baseUrl: process.env.MAILGATE_URL, apiKey: process.env.MAILGATE_KEY });

const result = await mail.send({
  to: process.argv[2] ?? 'someone@example.com',
  subject: 'Hello from Node',
  textBody: 'This message went through mailgate.',
});
console.log(result);

if (result.kind === 'accepted') {
  console.log(await mail.status(result.id));
}
