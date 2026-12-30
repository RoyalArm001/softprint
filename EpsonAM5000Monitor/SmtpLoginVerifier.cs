using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace EpsonAM5000Monitor;

internal static class SmtpLoginVerifier
{
    public static async Task VerifyAsync(string host, int port, string username, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException(AppText.Pick("Լրացրեք SMTP սերվերը։", "Enter the SMTP server."));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, timeout.Token);
        Stream stream = client.GetStream();
        StreamReader reader = new(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        StreamWriter writer = new(stream, Encoding.ASCII, 1024, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
        SslStream? tls = null;
        try
        {
            Require(await ReadResponseAsync(reader, timeout.Token), "220");
            await WriteLineAsync(writer, "EHLO printer-monitor.local", timeout.Token);
            var capabilities = await ReadResponseAsync(reader, timeout.Token);
            Require(capabilities, "250");
            if (!capabilities.Any(line => line.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(AppText.Pick(
                    "SMTP սերվերը STARTTLS չի առաջարկում։ Ստուգեք host-ը և port-ը (օր.՝ 587)։",
                    "SMTP server does not advertise STARTTLS. Check the host and port (e.g. 587)."));

            await WriteLineAsync(writer, "STARTTLS", timeout.Token);
            Require(await ReadResponseAsync(reader, timeout.Token), "220");
            reader.Dispose();
            writer.Dispose();

            tls = new SslStream(stream, leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token);
            stream = tls;
            reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            writer = new StreamWriter(stream, Encoding.ASCII, 1024, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            await WriteLineAsync(writer, "EHLO printer-monitor.local", timeout.Token);
            Require(await ReadResponseAsync(reader, timeout.Token), "250");
            await WriteLineAsync(writer, "AUTH LOGIN", timeout.Token);
            Require(await ReadResponseAsync(reader, timeout.Token), "334");
            await WriteLineAsync(writer, Convert.ToBase64String(Encoding.UTF8.GetBytes(username.Trim())), timeout.Token);
            Require(await ReadResponseAsync(reader, timeout.Token), "334");

            var passwordBytes = Encoding.UTF8.GetBytes(password);
            try
            {
                var base64Password = Convert.ToBase64String(passwordBytes);
                await WriteLineAsync(writer, base64Password, timeout.Token);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordBytes);
            }

            Require(await ReadResponseAsync(reader, timeout.Token), "235");
            await WriteLineAsync(writer, "QUIT", timeout.Token);
        }
        finally
        {
            reader.Dispose();
            writer.Dispose();
            tls?.Dispose();
        }
    }

    private static Task WriteLineAsync(StreamWriter writer, string line, CancellationToken token) =>
        writer.WriteLineAsync(line.AsMemory(), token);

    private static async Task<string[]> ReadResponseAsync(StreamReader reader, CancellationToken token)
    {
        var lines = new List<string>();
        var line = await reader.ReadLineAsync(token)
                   ?? throw new IOException(AppText.Pick(
                       "SMTP կապը փակվեց՝ մինչև պատասխանը ստանալը։",
                       "SMTP connection closed before receiving a response."));
        lines.Add(line);
        while (line.Length >= 4 && line[3] == '-')
        {
            line = await reader.ReadLineAsync(token)
                   ?? throw new IOException(AppText.Pick(
                       "SMTP կապը փակվեց՝ մինչև պատասխանը ստանալը։",
                       "SMTP connection closed before receiving a response."));
            lines.Add(line);
        }
        return lines.ToArray();
    }

    private static void Require(string[] response, string expectedCode)
    {
        if (response.Length == 0 || response[^1].Length < 3 || response[^1][..3] != expectedCode)
            throw new InvalidOperationException(string.Join(Environment.NewLine, response));
    }
}
