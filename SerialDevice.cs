using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Utilities
{
	[JsonObject(MemberSerialization.OptIn)]
	public class SerialDevice
	{
        public enum RtsModes { Enabled, Disabled, Toggle }

		static long instanceCount = 0;

		#region Fields

		USBSerialPort port;

        bool Transmitting;              // or waiting MillisecondsBetweenMessages or Bytes

		Stopwatch txSw = new Stopwatch();
		Stopwatch rxSw = new Stopwatch();

		Queue<string> CommandQ = new Queue<string>();
		public string LatestCommand;

		Thread txThread;
		AutoResetEvent txThreadSignal = new AutoResetEvent(false);
		Thread prxThread;
		AutoResetEvent prxThreadSignal = new AutoResetEvent(false);

		const int RXBUF_SIZE = 4096;
		byte[] rx;							// serial receive data buffer
		Crc rxCrc = null;

        public LogFile Log;
		[JsonProperty]//, DefaultValue(false)]
		public bool EscapeLoggedData { get; set; } = false;
        public string Escape(string s)
        {
            if (BinaryComms)
                return Utility.byte_string(s);
            if (EscapeLoggedData)
                return Regex.Escape(s);
            else
                return s;
        }

        [JsonProperty]//, DefaultValue(false)]
        public bool BinaryComms { get; set; } = false;

        public bool Disconnected = true;
		public Action<string> ResponseReceived;
		public bool ErrorCrc = false;
		public bool ErrorBufferOverflow = false;

		public uint ReceiveEvents = 0;
		public uint TotalBytesRead = 0;
		public uint ETXCount = 0;
		public uint ResponseCount = 0;

		const int MAX_CRC_ERRORS = 3;	// triggers a reset
		public uint CRCErrors = 0;
		public uint BufferOverflows = 0;
		public uint Resets = 0;
		public UInt16 rxCrcCode = 0;

        // Data that fails CRC check will be forwarded to 
        // ResponseReceived delegate anyway (but unaltered; i.e., 
        // including trailing whitespace and CRC code).
        public bool IgnoreCRCErrors = false;

		#endregion Fields

		#region Properties

		[JsonProperty]
		public SerialPortSettings PortSettings { get; set; }
		[JsonProperty]
		public int MillisecondsBetweenBytes { get; set; }       // time delay between transmitted characters
        [JsonProperty]
        public int MillisecondsBetweenMessages { get; set; }    // time delay between transmitted codewords (data+CRC+termchar)

        // Period of silence to be interpreted as message termination or completion
        [JsonProperty, DefaultValue(5)]
        public int MaxMillisecondsSilenceInMessage { get; set; } = 5;

        [JsonProperty]
		public CrcOptions CrcConfig { get; set; }               // if CRC is not to be used, leave or set CrcConfig = null

		[JsonProperty]
		public RtsModes RtsMode { get; set; } = RtsModes.Enabled;

        public long MillisecondsSinceLastTx => txSw.ElapsedMilliseconds;
		public long MillisecondsSinceLastRx => rxSw.ElapsedMilliseconds;
		public long LongestSilence => rxSw.Longest;

		public bool Idle => Disconnected || (CommandQ.Count == 0 && !Transmitting);

		public void WaitForIdle() { while (!Idle) Thread.Sleep(5); }

		#endregion Properties

		public SerialDevice(SerialPortSettings portSettings)
		{
			Configure(portSettings);
		}

		public void Configure(SerialPortSettings portSettings)
		{
			PortSettings = portSettings;
		}

		public SerialDevice(string portName, int baudRate) :
			this(new SerialPortSettings(portName, baudRate)) {}

		public SerialDevice(string portName) :
			this(new SerialPortSettings(portName)) {}

		// when empty constructor is used, Configure() and then Initialize() are required before use
		public SerialDevice() { }

		public void Initialize()
		{
			instanceCount++;
            SerialPortMonitor.PortArrived += OnPortConnected;
            SerialPortMonitor.PortRemoved += OnPortRemoved;
            rx = new byte[RXBUF_SIZE];
            Connect();
		}

		void Connect()
		{
            port = new USBSerialPort
            {
                DiscardNull = false,
                PortName = PortSettings.PortName,
                BaudRate = PortSettings.BaudRate,
                Parity = PortSettings.Parity,
                DataBits = PortSettings.DataBits,
                StopBits = PortSettings.StopBits,
                Handshake = PortSettings.Handshake,
                ReceivedBytesThreshold = 1,     // redundant; the default is 1
                ReadTimeout = 20,
                WriteTimeout = 20,
                Encoding = EncodingType.ASCII8
			};

            port.DataReceived += new
				SerialDataReceivedEventHandler(rxDetected);
            port.PinChanged += new
                SerialPinChangedEventHandler(PinChanged);

            try
            {
                port.Open();
                if (port.IsOpen)
                {
					Disconnected = false;
                    port.DiscardOutBuffer();
                    port.DiscardInBuffer();

					if (RtsMode == RtsModes.Enabled)
                        port.RtsEnable = true;
                    else if (RtsMode == RtsModes.Disabled)
                        port.RtsEnable = false;
                    else if (RtsMode == RtsModes.Toggle)
                        port.SetRtsControlToggle();
                    port.DtrEnable = true;

					// enable this thread to retrieve SerialPort data asynchronously
					rxThread = new Thread(receive) { Name = $"SerialDevice {instanceCount} receive", IsBackground = true };
					rxThread.Start();

					if (CrcConfig != null)
						rxCrc = new Crc(CrcConfig);

                    var prxThreadStart = (CrcConfig == null || CrcConfig.OmitTermChar) ? (ThreadStart)process_rx2 : process_rx;
					prxThread = new Thread(prxThreadStart) { Name = $"SerialDevice {instanceCount} process_rx2", IsBackground = true };
					prxThread.Start();

					txThread = new Thread(transmit) { Name = $"SerialDevice {instanceCount} transmit", IsBackground = true };
					txThread.Start();
				}
			}
			catch { }
		}

		// Disposing the USBSerialPort makes sure it is registered by Windows 
		// in HKEY_LOCAL_MACHINE\HARDWARE\DEVICEMAP\SERIALCOMM, so that 
		// SerialPort.GetPortNames() can re-detect the port.
		void Disconnect()
		{
            Disconnected = true;
            if (RtsMode == RtsModes.Toggle)
                port?.ClearRtsControlToggle();

            port?.Close();
			port?.Dispose();
			port = null;

            txThreadSignal.Set();
            rxThreadSignal.Set();
            prxThreadSignal.Set();
        }

        void OnPortConnected(string portName)
		{
			if (portName == PortSettings.PortName)
				Connect();
		}

		void OnPortRemoved(string portName)
		{
			if (portName == PortSettings.PortName)
				Disconnect();
		}

		public bool Command(string command)
		{
			if (string.IsNullOrEmpty(command))
                return false;
            lock (CommandQ) CommandQ.Enqueue(command);
			txThreadSignal.Set();   // release txThread block
			return !Disconnected;
		}

		public void Reset()
		{
			Disconnect();
			Connect();
			CRCErrors = 0;
			Resets++;
		}

		public void Close()
		{
			Disconnect();	// closes and disposes the port
		}

		// run transmit() in non-GUI thread
		// Paces the character transmission rate so a slower
		// embedded processor can complete its byte-received ISR
		// before another character arrives. (This is independent
		// of baud rate.)
		void transmit()
		{
			try
			{
				byte[] tx = { };						// transmit data buffer
				int txbOut = 0;
                Crc txCrc = null;
                if (CrcConfig != null)
                    txCrc = new Crc(CrcConfig);
				string command = "";
                txSw.Restart();

                while (port != null && !Disconnected)
				{
					if (txbOut < tx.Length)
					{
						try
						{
                            if (MillisecondsBetweenBytes == -1)     // do not pace characters
                            {
                                if (MillisecondsSinceLastTx >= MillisecondsBetweenMessages)
                                {
                                    port.Write(tx, 0, tx.Length);
                                    txbOut = tx.Length;
                                    txSw.Restart();
                                }
                                else
                                    Thread.Sleep(0);
                            }
                            else
                            {
                                if (MillisecondsSinceLastTx >= MillisecondsBetweenBytes)
                                {
                                    port.Write(tx, txbOut++, 1);
                                    txSw.Restart();
                                }
                                else
                                    Thread.Sleep(0);
                            }
                        }
                        catch(Exception e)
                        {
                            // ignore port write errors?
                            Log?.Record("Exception in SerialDevice transmit(): " + e.ToString());
                            // but take a breather
                            Thread.Sleep(Math.Max(20, MillisecondsBetweenMessages));
                        }
                    }
					else
					{
                        Transmitting = false;
                        LatestCommand = command;

                        if (CommandQ.Count > 0)
                        {
                            lock (CommandQ) command = CommandQ.Dequeue();
                            txbOut = 0;
                            if (CrcConfig == null)
                            {
                                tx = command.ToByteArray();
                            }
                            else
                            {
                                txCrc.Init();
                                tx = txCrc.Append(command);
                            }

                            Log?.Record("SerialDevice (transmit): " + Escape(command));
                            Transmitting = true;
                        }
                        else
                        {
                            txThreadSignal.WaitOne(1000);   // wait for a command
                        }
                    }
				}
			}
			catch (Exception e) { Notice.Send(e.ToString()); }
		}

		#region process received bytes

		///////////////////////////////////////////////////////
		volatile int Rxb_write = 0;		// place for next byte from receiver
		int Rxb_head = 0;               // location of first unretrieved byte

		///////////////////////////////////////////////////////
		// ring buffer pointer movement and state
		int advance(int p) { return ((p + 1) % RXBUF_SIZE); }
		int retreat2(int p) { return ((p + RXBUF_SIZE - 2) % RXBUF_SIZE); }

		// whether there's room for another byte from the receiver
		bool RxbFull() { return advance(Rxb_write) == Rxb_head; }

		bool RxbEmpty() { return Rxb_head == Rxb_write; }

		int ClearRxb() { Rxb_head = Rxb_write; return Rxb_head; }

		string rxbSequence(int tail)
		{
            if (tail >= Rxb_head)
            {
                return rx.ToString(Rxb_head, tail - Rxb_head);
            }
            else
            {
                return rx.ToString(Rxb_head, RXBUF_SIZE - Rxb_head) +
                    rx.ToString(0, tail);
            }
		}

		void handleCrcError()
		{
			ErrorCrc = true;
			CRCErrors++;
			if (CRCErrors > MAX_CRC_ERRORS) Reset();
		}

		// Scans through the rx buffer, extracts CRC-validated messages,
		// and sends them to the ResponseReceived delegate.
		// Runs in its own thread, prxThread.
        // Requires a valid (non-null) CrcConfig
		void process_rx()
		{
			try
			{
				int rxb_read = ClearRxb();
    		    rxCrc.Init();
				ErrorCrc = false;

				int bwuTermChar = 0;  // bytes with unexpected TermChar
				while (port != null && !Disconnected)
				{
					while (rxb_read != Rxb_write)
					{
						if (bwuTermChar > 0) bwuTermChar++;
						byte c = rx[rxb_read];
						if (c == CrcConfig.TermChar)
						{
							ETXCount++;
							if (rxCrc.Good())
							{
								string s = rxbSequence(retreat2(rxb_read)); // don't include CRC code
								Log?.Record("SerialDevice (process_rx): " + Escape(s.TrimEnd()));   // remove trailing whitespace
								ResponseReceived?.Invoke(s);
								ResponseCount++;
							}
							else bwuTermChar = 1;

							if (rxCrc.Good() || ErrorCrc)
							{
                                if (ErrorCrc && IgnoreCRCErrors)
                                {
                                    ResponseReceived?.Invoke(rxbSequence(rxb_read));
                                    ResponseCount++;
                                }

                                // start fresh on the next byte
                                rxb_read = Rxb_head = advance(rxb_read);
								bwuTermChar = 0;
								rxCrc.Init();
								ErrorCrc = false;
								continue;
							}
						}
						rxCrcCode = rxCrc.Update(c);
						rxb_read = advance(rxb_read);

						if (!ErrorCrc && bwuTermChar > 2)
						{
							handleCrcError();
							Log?.Record(Escape(rxbSequence(rxb_read)) + " [CRC Error]");
						}
					}
					if (ErrorBufferOverflow)
					{
						handleCrcError();
						rxb_read = ClearRxb();
					}
					// wait here until something more comes in
					prxThreadSignal.WaitOne();
				}
			}
			catch (Exception e) { Notice.Send(e.ToString()); }
		}

        // No TermChar; this version detects end of message by a period of silence.
        // the rx buffer is expected to contain a whole message
        void process_rx2()
        {
            try
            {
                while (prxThreadSignal.WaitOne() && port != null && !Disconnected)
                {
                    var tail = Rxb_write;

                    if (ErrorBufferOverflow)
                    {
                        ClearRxb();   // silently discard the (possibly partial) message
                        continue;
                    }

                    string s = rxbSequence(tail);
                    Rxb_head = tail;       // remove message from rx[] in any case

                    if (rxCrc != null)
                    {
                        rxCrc.Init();
                        ErrorCrc = false;
                        rxCrcCode = rxCrc.Update(s);
                        if (rxCrc.Good())
                            s = s.Substring(0, s.Length - 2);    // remove the CRC
                    }

                    if (rxCrc == null || rxCrc.Good())
                    {
                        if (s.Length > 0)
                        {
                            Log?.Record($"SerialDevice (process_rx2): {Escape(s.TrimEnd())}");
                            ResponseReceived?.Invoke(s);
                            ResponseCount++;
                        }
                    }
                    else        // !rxCrc.Good()
                    {
                        handleCrcError();
                        Log?.Record($"SerialDevice (process_rx2): \"{Escape(s)}\" [CRC Error]");
                    }
                }
            }
            catch (Exception e) { Notice.Send(e.ToString()); }
        }

        #endregion process received bytes


        // Transfer received bytes from the SerialPort buffer into this 
        // SerialDevice's rx buffer for processing
        static int xferBufferSize = RXBUF_SIZE;
		byte[] xferBuffer = new byte[xferBufferSize];
        void getRxData()
		{
			int n;
			try { n = port.Read(xferBuffer, 0, xferBufferSize); }
			catch { n = 0; }
			if (n == 0) return;
            rxSw.Restart();

            // This section copies the data in one or two chunks -- the fewest possible.
            // Two copy operations are needed if the message will wrap past the end 
            // of the rx buffer. Block-copying like this is faster than a simple
            // byte-copy loop, whenever messages are >= 2 bytes long.
            int availableBytes = Rxb_head > Rxb_write ? Rxb_head - Rxb_write : RXBUF_SIZE - Rxb_write + Rxb_head;
            if (ErrorBufferOverflow = n > availableBytes)           // assignment, not comparison
            {
                // If this ever happens, RXBUF_SIZE is too small; increase it.
                BufferOverflows++;
                return;     // the received data is lost; alternative is to wait for room in the rx
            }

            var end = Rxb_write + n - 1;
            var twoCopiesNeeded = end >= RXBUF_SIZE;
            if (twoCopiesNeeded)
            {
                end -= RXBUF_SIZE;
                var firstPart = n - end - 1;
                Array.Copy(xferBuffer, 0, rx, Rxb_write, firstPart);
                Array.Copy(xferBuffer, firstPart, rx, 0, end + 1);
            }
            else
                Array.Copy(xferBuffer, 0, rx, Rxb_write, n);
            Rxb_write = advance(end);

            TotalBytesRead += (uint)n;
            Log?.Record($"SerialDevice: \"{Escape(rxbSequence(Rxb_write))}\" (TotalBytesRead = {TotalBytesRead})");

            prxThreadSignal.Set();   // process what was received
        }


        // option to retrieve SerialPort data asynchronously
        Thread rxThread;
		AutoResetEvent rxThreadSignal = new AutoResetEvent(false);

        // Serial port data-received signals often arrive several times 
        // per millisecond, heralding as few as one byte each. This method
        // gives getRxData longer message fragments to process, with fewer calls.
        // When a signal arrives, it waits until a silence occurs before calling 
        // getRxData. This should let getRxData essentially always transfer
        // whole messages at a time.
        void receive()
		{
            bool signalReceived = false;
            while (port != null && !Disconnected)
            {
                try
                {
                    // In addition to calling getRxData after signals-plus-silence, this version
                    // calls getRxData every 500 ms if no signal arrives.
                    //if (!(signalReceived = rxThreadSignal.WaitOne(signalReceived ? MaxMillisecondsSilenceInMessage : 500)))
                    //    getRxData();

                    // This version does not call getRxData unless at least one signal arrives.
                    if (rxThreadSignal.WaitOne(signalReceived ? MaxMillisecondsSilenceInMessage : 500))
                        signalReceived = true;
                    else if (signalReceived)
                    {
                        getRxData();
                        signalReceived = false;
                    }
                }
                catch (Exception e) { Log?.Record($"SerialDevice: {e}"); }
            }
        }


        // This is an event handler invoked by port, a SerialPort.
        // Runs in a ThreadPool thread started by the SerialPort.
        void rxDetected(object sender, SerialDataReceivedEventArgs e)
		{
			ReceiveEvents++;
			//getRxData();			    // for synchronous data retrieval
			rxThreadSignal.Set();       // grab the data asynchronously
		}

        void PinChanged(object sender, SerialPinChangedEventArgs e)
        {
            Log?.Record($"A pin changed: {e.ToString()}");
        }
	}
}
