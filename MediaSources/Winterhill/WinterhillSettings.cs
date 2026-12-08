namespace opentuner.MediaSources.WinterHill
{ 
    public class WinterHillSettings
    {
        // websocket
        public string WinterHillWSHost = "192.168.0.122";
        public int WinterHillWSPort = 8080;
        public int WinterHillWSUdpBasePort = 9900;

        public byte DefaultInterface = 1;

        public string WinterHillUdpHost = "192.168.0.124";
        public int WinterHillUdpBasePort = 9900;

        // second PicoTuner on Ethernet in the same instance (#301): receivers 3 and 4
        public bool SecondPicoTuner = false;
        public string WinterHillUdpHost2 = "192.168.0.125";
        public int WinterHillUdpBasePort2 = 9910;
        public uint[] LNBVoltage2 = new uint[] { 0, 0 };


        public uint[] RFPort = new uint[] { 0, 0, 0, 0 };

        
        // lnba1, lnbb1, lnba2, lnbb2
        public uint[] LNBVoltage = new uint[] { 0, 0 };

        public uint[] DefaultFrequency = new uint[] { 10491500, 10491500, 10491500, 10491500 };
        public uint[] DefaultSR = new uint[] { 1500, 1500, 1500, 1500 };
        public uint[] DefaultOffset = new uint[] { 9750000, 9750000, 9750000, 9750000 };
        public uint[] DefaultVolume = new uint[] { 50, 50, 50, 50 };
        public int[] DefaultBalance = new int[] { 0, 0, 0, 0 };   // audio balance per receiver, -100 left .. 0 centre .. +100 right (#257)
        public bool[] DefaultMuted = new bool[] { true, true, true, true };
    }
}
