import { createServer, type Socket } from "node:net";
import { createServer as createHttpServer } from "node:http";
import { readFileSync } from "node:fs";
import { createSecureContext, TLSSocket } from "node:tls";

const smtpPort = Number(process.env.LOCAL_SMTP_PORT || 2525);
const httpPort = Number(process.env.LOCAL_EMAIL_INBOX_PORT || 8025);
const messages: Array<{ receivedAt: string; raw: string }> = [];
const tlsCertPath = process.env.LOCAL_SMTP_TLS_CERT;
const tlsKeyPath = process.env.LOCAL_SMTP_TLS_KEY;
if (Boolean(tlsCertPath) !== Boolean(tlsKeyPath)) {
  throw new Error("LOCAL_SMTP_TLS_CERT and LOCAL_SMTP_TLS_KEY must be configured together");
}
const secureContext = tlsCertPath && tlsKeyPath
  ? createSecureContext({ cert: readFileSync(tlsCertPath), key: readFileSync(tlsKeyPath) })
  : undefined;

function handleSmtp(socket: Socket | TLSSocket, isSecure = false): void {
  let buffer = "";
  let data = "";
  let inData = false;
  socket.setEncoding("utf8");
  if (!isSecure) socket.write("220 ghe-local-email ESMTP\r\n");
  socket.on("error", () => undefined);
  socket.on("data", (chunk: string) => {
    buffer += chunk;
    let newline: number;
    while ((newline = buffer.indexOf("\n")) >= 0) {
      const line = buffer.slice(0, newline).replace(/\r$/, "");
      buffer = buffer.slice(newline + 1);
      if (inData) {
        if (line === ".") {
          messages.push({ receivedAt: new Date().toISOString(), raw: data });
          if (messages.length > 50) messages.shift();
          data = "";
          inData = false;
          socket.write("250 queued\r\n");
        }
        else data += `${line}\n`;
      } else if (/^EHLO\b/i.test(line) || /^HELO\b/i.test(line)) {
        const startTls = !isSecure && secureContext ? "250-STARTTLS\r\n" : "";
        socket.write(`250-ghe-local-email\r\n${startTls}250 SIZE 1000000\r\n`);
      } else if (/^STARTTLS$/i.test(line) && !isSecure && secureContext) {
        socket.write("220 Ready to start TLS\r\n", () => {
          socket.removeAllListeners("data");
          const tlsSocket = new TLSSocket(socket, { isServer: true, secureContext });
          handleSmtp(tlsSocket, true);
        });
        return;
      } else if (/^DATA$/i.test(line)) {
        inData = true;
        socket.write("354 end with <CRLF>.<CRLF>\r\n");
      } else if (/^QUIT$/i.test(line)) {
        socket.end("221 bye\r\n");
      } else {
        socket.write("250 ok\r\n");
      }
    }
  });
}

createServer(handleSmtp).listen(smtpPort, "127.0.0.1", () => console.log(`Local SMTP emulator listening on 127.0.0.1:${smtpPort}`));
createHttpServer((request, response) => {
  response.setHeader("content-type", "application/json");
  if (request.method === "DELETE" && request.url === "/messages") {
    messages.length = 0;
    response.end(JSON.stringify({ cleared: true }));
    return;
  }
  if (request.method === "GET" && request.url === "/messages") {
    response.end(JSON.stringify(messages));
    return;
  }
  response.statusCode = 404;
  response.end(JSON.stringify({ error: "Not found" }));
}).listen(httpPort, "127.0.0.1", () => console.log(`Local email inbox at http://127.0.0.1:${httpPort}`));
