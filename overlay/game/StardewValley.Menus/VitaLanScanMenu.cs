using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using Lidgren.Network;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewValley.Network;

namespace StardewValley.Menus;

/// <summary>Port: "Join LAN Game" as a browser: sweeps the Vita's own /24 with Lidgren discovery requests (UDP 24642, the
/// same request <see cref="LidgrenServer" /> answers for the vanilla client) and lists the hosts that reply, instead of
/// asking for an address to type every time.</summary>
/// <remarks>
/// Unicast, not broadcast: newlib has no interface enumeration (<c>getifaddrs</c>/<c>SIOCGIFCONF</c>) and Lidgren's
/// <c>NetPeer.DiscoverLocalPeers</c> needs it for the broadcast address; 254 small requests work with plain UDP sockets
/// and take a couple of seconds. The reply carries the host's protocol version only (<see cref="LidgrenServer" />'s
/// sendVersionInfo sends the version and a fixed name), so a row shows the address and whether the versions match --
/// there is no farm name to show for a PC host. Hosts answer only with "Enable IP Connections" on, the same condition
/// that lets an address typed by hand connect. The address typed by hand stays one button away.
/// </remarks>
internal sealed class VitaLanScanMenu : IClickableMenu
{
	/// <summary>The co-op port the game hosts on (LidgrenServer.defaultPort).</summary>
	private const int LanPort = 24642;

	private const int RowHeight = 44;
	private const int MaxRows = 6;
	/// <summary>How long the list keeps collecting replies after the last request went out.</summary>
	private const int ScanWindowMs = 2500;
	/// <summary>Requests sent per update: 254 at once is a visible hitch, 32 per tick is not.</summary>
	private const int RequestsPerTick = 32;

	private sealed class Reply
	{
		public string Address;
		public string Version;
		public bool Matches;
	}

	private readonly IClickableMenu back;
	private readonly Action manualEntry;
	private readonly List<Reply> replies = new List<Reply>();
	private readonly HashSet<string> seen = new HashSet<string>();
	private readonly ClickableComponent[] rows = new ClickableComponent[MaxRows];
	private readonly Stopwatch clock = Stopwatch.StartNew();

	private NetClient peer;
	private string localAddress = "";
	private string prefix = "";
	private string problem;
	private int nextHost = 1;
	private int scanStartedMs = -1;
	private int lastRequestMs;
	private int selected;
	private int scroll;

	private bool returnPending;
	private bool manualPending;
	private string connectTo;

	public VitaLanScanMenu(IClickableMenu back, Action manualEntry)
		: base(0, 0, Math.Min(760, Game1.uiViewport.Width - 32), Math.Min(600, Game1.uiViewport.Height - 24))
	{
		this.back = back;
		this.manualEntry = manualEntry;
		xPositionOnScreen = (Game1.uiViewport.Width - width) / 2;
		yPositionOnScreen = (Game1.uiViewport.Height - height) / 2;
		allClickableComponents = new List<ClickableComponent>(MaxRows);
		int top = RowsTop();
		for (int i = 0; i < MaxRows; i++)
		{
			rows[i] = new ClickableComponent(new Rectangle(xPositionOnScreen + 24, top + i * RowHeight, width - 48, RowHeight - 4), "")
			{
				myID = i + 1,
				upNeighborID = i > 0 ? i : -1,
				downNeighborID = i < MaxRows - 1 ? i + 2 : -1,
				leftNeighborID = -1,
				rightNeighborID = -1
			};
			allClickableComponents.Add(rows[i]);
		}
		StartScan();
		if (Game1.options.SnappyMenus)
		{
			snapToDefaultClickableComponent();
		}
	}

	private int RowsTop()
	{
		return yPositionOnScreen + 128;
	}

	// TitleMenu forwards pad events and Game1 turns Cross into a click, as the other Vita menus do.
	public override bool areGamePadControlsImplemented()
	{
		return false;
	}

	/// <summary>TitleMenu's Back handling would close the whole title submenu; Circle returns to the co-op menu instead.</summary>
	public override bool readyToClose()
	{
		return false;
	}

	public override void receiveGamePadButton(Buttons button)
	{
		if (button == Buttons.B || button == Buttons.Back)
		{
			returnPending = true;
		}
		else if (button == Buttons.Y)
		{
			StartScan();
		}
		else if (button == Buttons.X)
		{
			manualPending = true;
		}
	}

	public override void receiveKeyPress(Keys key)
	{
		if (key == Keys.Escape)
		{
			returnPending = true;
			return;
		}
		if (key == Keys.Enter || key == Keys.Space)
		{
			JoinSelected();
			return;
		}
		if (Game1.options.doesInputListContain(Game1.options.moveUpButton, key))
		{
			Move(-1);
			return;
		}
		if (Game1.options.doesInputListContain(Game1.options.moveDownButton, key))
		{
			Move(1);
			return;
		}
		base.receiveKeyPress(key);
	}

	public override void snapToDefaultClickableComponent()
	{
		currentlySnappedComponent = rows[0];
		snapCursorToCurrentSnappedComponent();
	}

	public override void performHoverAction(int x, int y)
	{
		for (int i = 0; i < MaxRows; i++)
		{
			if (!rows[i].containsPoint(x, y))
			{
				continue;
			}
			if (i >= VisibleCount())
			{
				return;
			}
			selected = scroll + i;
			currentlySnappedComponent = rows[i];
			break;
		}
	}

	public override void receiveLeftClick(int x, int y, bool playSound = true)
	{
		// Ignore the click repeats of holding A/Cross longer than 650 ms.
		if (Game1.options.gamepadControls && Game1.input.GetGamePadState().IsButtonDown(Buttons.A) && Game1.oldPadState.IsButtonDown(Buttons.A))
		{
			return;
		}
		for (int i = 0; i < MaxRows; i++)
		{
			if (!rows[i].containsPoint(x, y))
			{
				continue;
			}
			if (i >= VisibleCount())
			{
				return;
			}
			selected = scroll + i;
			currentlySnappedComponent = rows[i];
			JoinSelected();
			return;
		}
	}

	/// <summary>Rows with a reply behind them (the list is short until the sweep finds something).</summary>
	private int VisibleCount()
	{
		return Math.Min(MaxRows, replies.Count - scroll);
	}

	private void Move(int step)
	{
		if (replies.Count == 0)
		{
			return;
		}
		selected = (selected + step + replies.Count) % replies.Count;
		if (selected < scroll)
		{
			scroll = selected;
		}
		else if (selected >= scroll + MaxRows)
		{
			scroll = selected - MaxRows + 1;
		}
		currentlySnappedComponent = rows[selected - scroll];
		snapCursorToCurrentSnappedComponent();
		Game1.playSound("shiny4");
	}

	private void StartScan()
	{
		ShutdownPeer();
		replies.Clear();
		seen.Clear();
		selected = 0;
		scroll = 0;
		problem = null;
		nextHost = 1;
		scanStartedMs = -1;
		lastRequestMs = -1;

		localAddress = VitaPlatform.GetHostIpAddress(forceRefresh: true) ?? "";
		prefix = Prefix(localAddress);
		if (prefix == null)
		{
			problem = string.IsNullOrEmpty(localAddress) ? "No network address: connect the Vita to Wi-Fi." : "Cannot search from " + localAddress + ": type the host's address instead.";
			return;
		}
		try
		{
			NetPeerConfiguration config = new NetPeerConfiguration("StardewValley");
			config.EnableMessageType(NetIncomingMessageType.DiscoveryResponse);
			config.EnableMessageType(NetIncomingMessageType.Error);
			peer = new NetClient(config);
			peer.Start();
		}
		catch (Exception e)
		{
			peer = null;
			problem = "Cannot open the network: " + e.Message;
			return;
		}
		scanStartedMs = (int)clock.ElapsedMilliseconds;
		SendRequests();
	}

	/// <summary>"192.168.1.7" -> "192.168.1." when the address is a private IPv4 one; null otherwise (no /24 to sweep).</summary>
	private static string Prefix(string address)
	{
		if (string.IsNullOrEmpty(address) || !IPAddress.TryParse(address, out IPAddress ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
		{
			return null;
		}
		byte[] bytes = ip.GetAddressBytes();
		bool privateAddress = bytes[0] == 10 || (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31);
		if (!privateAddress)
		{
			return null;
		}
		return bytes[0] + "." + bytes[1] + "." + bytes[2] + ".";
	}

	/// <summary>Sends the next <see cref="RequestsPerTick" /> discovery requests, skipping the Vita's own address.</summary>
	private void SendRequests()
	{
		if (peer == null)
		{
			return;
		}
		for (int sent = 0; sent < RequestsPerTick && nextHost <= 254; sent++)
		{
			string host = prefix + nextHost++;
			if (host == localAddress)
			{
				continue;
			}
			try
			{
				peer.DiscoverKnownPeer(new IPEndPoint(IPAddress.Parse(host), LanPort));
			}
			catch (Exception)
			{
				// One bad address must not stop the sweep.
			}
		}
		lastRequestMs = (int)clock.ElapsedMilliseconds;
	}

	/// <summary>Collects the discovery replies that arrived since the last update.</summary>
	private void Pump()
	{
		if (peer == null)
		{
			return;
		}
		for (int guard = 0; guard < 64; guard++)
		{
			NetIncomingMessage message;
			try
			{
				message = peer.ReadMessage();
			}
			catch (Exception)
			{
				return;
			}
			if (message == null)
			{
				return;
			}
			try
			{
				if (message.MessageType == NetIncomingMessageType.DiscoveryResponse && message.SenderEndPoint != null)
				{
					string version = "";
					try
					{
						version = message.ReadString();
					}
					catch (Exception)
					{
					}
					string address = message.SenderEndPoint.Address.ToString();
					if (seen.Add(address))
					{
						replies.Add(new Reply
						{
							Address = address,
							Version = version,
							Matches = version == Multiplayer.protocolVersion
						});
						replies.Sort((a, b) => CompareAddresses(a.Address, b.Address));
						SortBelow();
					}
				}
			}
			finally
			{
				peer.Recycle(message);
			}
		}
	}

	/// <summary>Keeps the selected reply on the same host after a re-sort.</summary>
	private void SortBelow()
	{
		if (selected >= replies.Count)
		{
			selected = Math.Max(0, replies.Count - 1);
		}
		if (selected < scroll)
		{
			scroll = selected;
		}
		else if (selected >= scroll + MaxRows)
		{
			scroll = selected - MaxRows + 1;
		}
	}

	private static int CompareAddresses(string a, string b)
	{
		string[] left = a.Split('.');
		string[] right = b.Split('.');
		for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
		{
			int cmp = int.Parse(left[i]).CompareTo(int.Parse(right[i]));
			if (cmp != 0)
			{
				return cmp;
			}
		}
		return left.Length.CompareTo(right.Length);
	}

	private static void SetMenu(IClickableMenu menu)
	{
		if (Game1.activeClickableMenu is TitleMenu)
		{
			TitleMenu.subMenu = menu;
		}
		else
		{
			Game1.activeClickableMenu = menu;
		}
	}

	private void JoinSelected()
	{
		if (selected >= replies.Count)
		{
			return;
		}
		connectTo = replies[selected].Address;
	}

	private void ShutdownPeer()
	{
		if (peer == null)
		{
			return;
		}
		try
		{
			peer.Shutdown("done");
		}
		catch (Exception)
		{
		}
		peer = null;
	}

	public override void update(GameTime time)
	{
		base.update(time);

		if (returnPending)
		{
			returnPending = false;
			ShutdownPeer();
			Game1.playSound("bigDeSelect");
			SetMenu(back);
			return;
		}
		if (manualPending)
		{
			manualPending = false;
			ShutdownPeer();
			Game1.playSound("smallSelect");
			manualEntry?.Invoke();
			return;
		}
		if (connectTo != null)
		{
			string address = connectTo;
			connectTo = null;
			ShutdownPeer();
			if (address != null)
			{
				try
				{
					Game1.playSound("select");
					SetMenu(new FarmhandMenu(Game1.multiplayer.InitClient(new LidgrenClient(address))));
				}
				catch (Exception e)
				{
					problem = "Cannot connect: " + e.Message;
				}
			}
			return;
		}

		Pump();
		int now = (int)clock.ElapsedMilliseconds;
		if (nextHost <= 254)
		{
			SendRequests();
		}
		else if (scanStartedMs >= 0 && now - lastRequestMs > ScanWindowMs)
		{
			// The sweep answered everything it is going to; keep the socket for a rescan but stop asking.
			scanStartedMs = -1;
		}
	}

	public override void draw(SpriteBatch b)
	{
		drawTextureBox(b, Game1.mouseCursors, new Rectangle(432, 439, 9, 9), xPositionOnScreen, yPositionOnScreen, width, height, Color.White, 4f);
		VitaUiText.DrawFittedLabel(b, "Join LAN Game", new Rectangle(xPositionOnScreen + 28, yPositionOnScreen + 16, width - 56, 44));

		string status;
		if (problem != null)
		{
			status = problem;
		}
		else if (nextHost <= 254)
		{
			status = "Searching " + prefix + "x  " + (nextHost - 1) + "/254";
		}
		else if (scanStartedMs >= 0)
		{
			status = "Searching " + prefix + "x  " + replies.Count + " found";
		}
		else
		{
			status = prefix + "x  " + replies.Count + (replies.Count == 1 ? " host" : " hosts");
		}
		VitaUiText.DrawFittedLabel(b, status, new Rectangle(xPositionOnScreen + 28, yPositionOnScreen + 64, width - 56, 32), Game1.textColor * 0.85f, left: true, small: true);

		if (replies.Count == 0)
		{
			string empty = (nextHost <= 254 || scanStartedMs >= 0) ? "Looking for hosting games..." : (problem != null ? "" : "No game answered on this network.");
			VitaUiText.DrawFittedLabel(b, empty, new Rectangle(xPositionOnScreen + 32, RowsTop() + 40, width - 64, 40), Game1.textColor * 0.7f, left: true, small: true);
		}

		int visible = VisibleCount();
		for (int i = 0; i < visible; i++)
		{
			Rectangle row = rows[i].bounds;
			Reply reply = replies[scroll + i];
			if (scroll + i == selected)
			{
				drawTextureBox(b, Game1.mouseCursors, new Rectangle(432, 439, 9, 9), row.X - 8, row.Y - 2, row.Width + 16, row.Height + 4, Color.Wheat, 4f, drawShadow: false);
			}
			VitaUiText.DrawFittedLabel(b, reply.Address + ":" + LanPort, new Rectangle(row.X + 12, row.Y, row.Width - 200, row.Height), Game1.textColor, left: true);
			string version = string.IsNullOrEmpty(reply.Version) ? "" : reply.Version;
			string right = reply.Matches ? version : version + "  !";
			VitaUiText.DrawFittedLabel(b, right, new Rectangle(row.Right - 176, row.Y, 164, row.Height), reply.Matches ? Game1.textColor * 0.8f : new Color(235, 160, 140), left: false, small: true);
		}

		Rectangle footer = new Rectangle(xPositionOnScreen + 28, yPositionOnScreen + height - 96, width - 56, 28);
		if (replies.Count > 0)
		{
			VitaUiText.DrawFittedLabel(b, "Cross: join    Triangle: search again", footer, Game1.textColor * 0.85f, left: true, small: true);
			footer.Y += 30;
		}
		VitaUiText.DrawFittedLabel(b, "Square: type the address    Circle: back", footer, Game1.textColor * 0.85f, left: true, small: true);
		base.draw(b);
	}
}
