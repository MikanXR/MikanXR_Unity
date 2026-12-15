using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;

namespace MikanXR.Unity.Tests
{
	// A client of the editor's automation server: a loopback text channel where each command is
	// one line and each reply is a line count followed by that many lines. The server is off
	// unless the editor was started with -automationServer or the project setting is on, so a
	// test that needs it is skipped when nothing listens.
	public class MikanAutomationTestClient : IDisposable
	{
		public const int DefaultPort = 21120;

		private readonly TcpClient _tcpClient;
		private readonly NetworkStream _stream;
		private readonly List<byte> _received = new List<byte>();
		private readonly byte[] _chunk = new byte[4096];

		private MikanAutomationTestClient(TcpClient tcpClient)
		{
			_tcpClient = tcpClient;
			_stream = tcpClient.GetStream();
			_stream.ReadTimeout = 5000;
			_stream.WriteTimeout = 5000;
		}

		// Null when no automation server listens
		public static MikanAutomationTestClient TryConnect(int port = DefaultPort)
		{
			var tcpClient = new TcpClient();
			try
			{
				tcpClient.Connect("127.0.0.1", port);
				return new MikanAutomationTestClient(tcpClient);
			}
			catch (SocketException)
			{
				tcpClient.Close();
				return null;
			}
		}

		// Sends one command and returns its reply lines
		public List<string> Send(string command)
		{
			byte[] line = Encoding.UTF8.GetBytes(command + "\n");
			_stream.Write(line, 0, line.Length);

			int lineCount = int.Parse(ReadLine());
			var reply = new List<string>(lineCount);
			for (int index = 0; index < lineCount; ++index)
			{
				reply.Add(ReadLine());
			}

			return reply;
		}

		// The reply's first line, or empty for a reply with none
		public string SendForLine(string command)
		{
			List<string> reply = Send(command);
			return reply.Count > 0 ? reply[0] : "";
		}

		private string ReadLine()
		{
			while (true)
			{
				int end = _received.IndexOf((byte)'\n');
				if (end >= 0)
				{
					string text = Encoding.UTF8.GetString(_received.ToArray(), 0, end).TrimEnd('\r');
					_received.RemoveRange(0, end + 1);
					return text;
				}

				int read = _stream.Read(_chunk, 0, _chunk.Length);
				if (read <= 0)
				{
					throw new InvalidOperationException("The automation server closed the connection");
				}

				for (int index = 0; index < read; ++index)
				{
					_received.Add(_chunk[index]);
				}
			}
		}

		public void Dispose()
		{
			_stream.Dispose();
			_tcpClient.Close();
		}
	}
}
