using System;
using System.Net;
using System.Text;
using System.Net.Sockets;
using Serilog;
using opentuner.Utilities;

namespace opentuner.MediaSources.WinterHill
{
    public partial class WinterHillSource
    {
        UdpClient WH_Client = new UdpClient();

        // One or two PicoTuners on Ethernet (#301). Each has its own IP address and base port and two receivers: receivers 1
        // and 2 belong to the first one, 3 and 4 to the second one.
        private const int ReceiversPerPicoTuner = 2;

        private readonly UDPClient[] _status_clients = new UDPClient[2];     // one status listener per PicoTuner

        private string UdpHost(int unit)
        {
            return unit == 0 ? _settings.WinterHillUdpHost : _settings.WinterHillUdpHost2;
        }

        private int UdpBasePort(int unit)
        {
            return unit == 0 ? _settings.WinterHillUdpBasePort : _settings.WinterHillUdpBasePort2;
        }

        private uint[] LnbVoltages(int unit)
        {
            return unit == 0 ? _settings.LNBVoltage : _settings.LNBVoltage2;
        }

        private void ConnectWinterHillUDP()
        {
            for (int unit = 0; unit < ts_devices / ReceiversPerPicoTuner; unit++)
            {
                Log.Information("PicoTuner " + (unit + 1) + ": " + UdpHost(unit) + ", base port " + UdpBasePort(unit));

                _status_clients[unit] = new UDPClient(UdpBasePort(unit) + 1, unit);     // the ID says which PicoTuner it is
                _status_clients[unit].DataReceived += Longmynd_status_DataReceived;
                _status_clients[unit].ConnectionStatusChanged += Longmynd_status_ConnectionStatusChanged;
                _status_clients[unit].Connect();
            }
        }

        private void Longmynd_status_ConnectionStatusChanged(object sender, bool connection_status)
        {
            if (connection_status)
            {
                Log.Information("UDP Status Port Connected");
            }
            else
                Log.Warning("UDP Status Port Disconnected");
        }

        public void DisconnectWinterHillUDP()
        {
            foreach (var status_client in _status_clients)
                status_client?.Close();
        }

        private void Longmynd_status_DataReceived(object sender, byte[] e)
        {
            // Log.Information("Status Data Received");

            var data = Encoding.ASCII.GetString(e);

            int unit = ((UDPClient)sender).getID();
            int udp_base_port = UdpBasePort(unit);

            string[] status_strings = data.Split('\n');

            monitorMessage mm = new monitorMessage();
            mm.type = "RX";
            mm.timestamp = 0;
            mm.rx = new ReceiverMessage[3];
            mm.rx[0] = new ReceiverMessage();
            mm.rx[1] = new ReceiverMessage();
            mm.rx[2] = new ReceiverMessage();

            mm.rx[0].rx = 99;
            mm.rx[1].rx = 99;
            mm.rx[2].rx = 99;

            int receiver = 1;

            for (int c = 0; c <  status_strings.Length; c++)
            {
                string[] dt = status_strings[c].Trim().Split(',');


                switch(dt[0])
                {
                    case "$0":

                        int receiver_num = udp_base_port % 100;

                        receiver = Convert.ToInt32(dt[1]) - receiver_num;

                        if (receiver < 1 || receiver > 2 )
                        {
                            //Log.Information( "receiver: " + receiver.ToString() + " : " + status_strings[c]);
                            return;
                        }
                        
                        break;
                    case "$1":
                        switch(dt[1].Trim())
                        {
                            case "DVB-S2":
                                mm.rx[receiver].scanstate = 2;
                                break;
                            case "DVB-S1":
                                mm.rx[receiver].scanstate = 3;
                                break;
                            case "header":
                                mm.rx[receiver].scanstate = 1;
                                break;
                            case "search":
                                mm.rx[receiver].scanstate = 0;
                                break;
                            case "lost":
                                mm.rx[receiver].scanstate = 0;
                                break;
                            default:
                                Log.Warning("WH: Don't know how to decode: " + dt[1]);
                                mm.rx[receiver].scanstate = 1;
                                break;
                        }
                        break;
                    case "$6":
                        mm.rx[receiver].frequency = dt[1];
                        break;
                    case "$9":
                        mm.rx[receiver].symbol_rate = dt[1];
                        break;
                    case "$12":
                        mm.rx[receiver].mer = dt[1];
                        break;
                    case "$13":
                        mm.rx[receiver].service_name = dt[1]; 
                        break;
                    case "$14":
                        mm.rx[receiver].service_provider_name = dt[1]; 
                        break;
                    case "$15":
                        mm.rx[receiver].null_percentage = dt[1]; 
                        break;
                    case "$18":
                        mm.rx[receiver].modcod = dt[1];
                        break;
                    case "$30":
                        mm.rx[receiver].dbmargin = dt[1];
                        break;

                    case "$33":
                        //Log.Information(dt[1]);

                        if (dt[1].Trim() == "TOP")
                        {
                            mm.rx[receiver].rfport = 0;
                        }
                        else
                        {
                            mm.rx[receiver].rfport = 1;
                        }
                        break;

                    case "$92":
                        string[] ts_data = dt[1].Split(':');

                        if (ts_data.Length > 1)
                        {
                            mm.rx[receiver].ts_addr = ts_data[0];
                            mm.rx[receiver].ts_port = ts_data[1];
                        }
                        break;

                    default:
                        //Log.Information("Unknown status string: " + status_strings[c]);
                        break;
                }
            }

            if (mm.rx[receiver].service_name == null)
                mm.rx[receiver].service_name = "";

            if (mm.rx[receiver].service_provider_name == null)
                mm.rx[receiver].service_provider_name = "";

            if (mm.rx[receiver].mer == null) 
                mm.rx[receiver].mer = "";

            if (mm.rx[receiver].modcod == null)
                mm.rx[receiver].modcod = "";

            if (mm.rx[receiver].dbmargin == null)
                mm.rx[receiver].dbmargin = "";

            if (mm.rx[receiver].ts_port == null) 
                mm.rx[receiver].ts_port = "";

            if (mm.rx[receiver].ts_addr == null)
                mm.rx[receiver].ts_addr = "";


            mm.rx[receiver].rx = receiver;

            UpdateInfo(mm, unit * ReceiversPerPicoTuner);
        }


        // plug 0 and 1: LNB-A and LNB-B of the first PicoTuner, 2 and 3: of the second one
        public void UDPSetVoltage(int plug, uint voltage)
        {
            int unit = plug / ReceiversPerPicoTuner;
            int local_plug = plug % ReceiversPerPicoTuner;

            IPEndPoint WinterHill_end_point = new IPEndPoint(IPAddress.Parse(UdpHost(unit)), UdpBasePort(unit) + 21);

            string command2 = "";
            string vg = "vgx";

            if (local_plug == 0)
            {
                vg = "vgx";
            }
            else
            {
                vg = "vgy";
            }
            switch (voltage)
            {
                case 0: command2 =  ("[to@wh] " + vg + "=OFF"); break;
                case 13: command2 = ("[to@wh] " + vg + "=LO"); break;
                case 18: command2 = ("[to@wh] " + vg + "=HI"); break;
            }

            LnbVoltages(unit)[local_plug] = voltage;

            Log.Information(command2);

            byte[] outStream = Encoding.ASCII.GetBytes(command2);
            try
            {
                WH_Client.Client.SendTo(outStream, WinterHill_end_point);
            }
            catch
            {
                Console.WriteLine("Error sending UDP Command");
            }

        }

        public void UDPSetFrequency(int device, int freq, int sr)
        {
            int unit = device / ReceiversPerPicoTuner;
            int local_receiver = device % ReceiversPerPicoTuner;
            string host = UdpHost(unit);

            int base_port = UdpBasePort(unit) + 21 + local_receiver;

            int receiver_num = (UdpBasePort(unit) % 100) + 1 + local_receiver;

            IPEndPoint WinterHill_end_point = new IPEndPoint(IPAddress.Parse(host), base_port );

            Log.Information("UDP Set Frequency Device: " + device + " : " + host + " : " + base_port.ToString() );
            
            try
            {
                VideoChangeCB?.Invoke(device + 1, false);
                playing[device] = false;
                demodstate[device] = -1;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "WinterHill: stopping the video failed");
            }

            string command = "[to@wh] rcv=" + receiver_num.ToString() + ",freq=" + freq.ToString() + ",offset=" + _current_offset[device].ToString() + ",srate=" + sr.ToString()  + ",fplug=" + (_settings.RFPort[device] == 0 ? "A" : "B") + "\n";

            Log.Information(command);

            byte[] outStream = Encoding.ASCII.GetBytes(command);
            try
            {
                Log.Information("Setting WH UDP Frequency: " + freq.ToString());
                WH_Client.Client.SendTo(outStream, WinterHill_end_point);
            }
            catch
            {
                Console.WriteLine("Error sending UDP Command");
            }
        }

    }
}
