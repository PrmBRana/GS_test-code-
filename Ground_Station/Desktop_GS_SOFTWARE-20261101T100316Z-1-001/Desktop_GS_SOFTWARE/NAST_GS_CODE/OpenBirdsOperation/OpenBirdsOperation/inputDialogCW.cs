using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace OpenBirdsOperation
{
    public partial class inputDialogCW : Form
    {
        private string cwAccum = "";
        private bool cwJustReceivedCwrx = false;
        private bool cwReadyForNewBeacon = false;

        public event Action<string, Color, string, string, string> OnCwPanelUpdated;

        private static readonly Dictionary<string, char> MorseToChar = new Dictionary<string, char>
        {
            { ".-", 'A' }, { "-...", 'B' }, { "-.-.", 'C' }, { "-..", 'D' },
            { ".", 'E' }, { "..-.", 'F' }, { "--.", 'G' }, { "....", 'H' },
            { "..", 'I' }, { ".---", 'J' }, { "-.-", 'K' }, { ".-..", 'L' },
            { "--", 'M' }, { "-.", 'N' }, { "---", 'O' }, { ".--.", 'P' },
            { "--.-", 'Q' }, { ".-.", 'R' }, { "...", 'S' }, { "-", 'T' },
            { "..-", 'U' }, { "...-", 'V' }, { ".--", 'W' }, { "-..-", 'X' },
            { "-.--", 'Y' }, { "--..", 'Z' },
            { "-----", '0' }, { ".----", '1' }, { "..---", '2' }, { "...--", '3' },
            { "....-", '4' }, { ".....", '5' }, { "-....", '6' }, { "--...", '7' },
            { "---..", '8' }, { "----.", '9' },
            { ".-.-.-", '.' }, { "--..--", ',' }, { "..--..", '?' }, { "-....-", '-' },
            { "-..-.", '/' }, { "---...", ':' }, { "-.-.-.", ';' }, { "-...-", '=' }
        };

        public inputDialogCW()
        {
            InitializeComponent();
            operationMain.ApplyDecoderDialogTheme(this, operationMain.IsDarkThemeActive);
        }

        private void inputDialogCW_Load(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(lblState.Text))
            {
                SetState("IDLE", Color.FromArgb(51, 65, 85));
            }
        }

        private void btnClose_Click(object sender, EventArgs e)
        {
            this.Close();
        }

        private void btnClear_Click(object sender, EventArgs e)
        {
            cwAccum = "";
            cwJustReceivedCwrx = false;
            rTBoxCwLog.Clear();
            lblLiveText.Text = "(waiting for Morse beacon)";
            lblLastText.Text = "—";
            lblRssi.Text = "RSSI: -- dBm";
            SetState("IDLE", Color.FromArgb(51, 65, 85));
            ResetTelemetryCards();
            NotifyMainBanner();
        }

        public void SetState(string stateText, Color bgColor)
        {
            lblState.Text = stateText;
            lblState.BackColor = bgColor;
            lblState.ForeColor = Color.White;
            NotifyMainBanner();
        }

        public void SetRssi(int rssi)
        {
            lblRssi.Text = $"RSSI: {rssi} dBm";
            NotifyMainBanner();
        }

        private void NotifyMainBanner()
        {
            OnCwPanelUpdated?.Invoke(lblState.Text, lblState.BackColor, lblRssi.Text, lblLiveText.Text, lblLastText.Text);
        }

        public void SyncStateFromMain(string stateText, Color stateColor, string rssiText, string liveText, string lastText, IEnumerable<string> historyLines)
        {
            lblState.Text = stateText;
            lblState.BackColor = stateColor;
            lblState.ForeColor = Color.White;
            lblRssi.Text = rssiText;
            lblLiveText.Text = liveText;
            lblLastText.Text = lastText;

            if (historyLines != null && rTBoxCwLog.TextLength == 0)
            {
                foreach (var hLine in historyLines)
                {
                    FeedLine(hLine);
                }
            }
        }

        public void ResetTelemetryCards()
        {
            txtBatV.Text = "-- V";
            txtSolV.Text = "-- V";
            txtAntT.Text = "-- °C";
            txtBatT.Text = "-- °C";
            txtBpbt.Text = "-- °C";

            txtI3v3.Text = "-- A";
            txtSolI.Text = "-- A";
            txtBatI.Text = "-- A";
            txtFlag1.Text = "--";
            txtFlag2.Text = "--";
            txtWdtRst.Text = "--";
        }

        public void FeedLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            string[] subLines = line.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var sub in subLines)
            {
                if (string.IsNullOrWhiteSpace(sub)) continue;
                rTBoxCwLog.AppendText(sub + Environment.NewLine);
                rTBoxCwLog.SelectionStart = rTBoxCwLog.Text.Length;
                rTBoxCwLog.ScrollToCaret();

                ProcessSingleLine(sub);
            }
        }

        private static string Tail120(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Length <= 120 ? s : s.Substring(s.Length - 120);
        }

        private void HandleDecodedOrPartialCwText(string txt)
        {
            if (string.IsNullOrWhiteSpace(txt)) return;
            txt = txt.Trim();

            if (IsCwBeaconComplete(txt))
            {
                cwAccum = txt;
                lblLiveText.Text = txt;
                lblLastText.Text = txt;
                SetState("DECODED", Color.FromArgb(21, 128, 61));
                ExtractAndDisplayTelemetry(txt, false);
            }
            else
            {
                if (txt.Length > cwAccum.Length)
                {
                    cwAccum = txt;
                }
                string liveTxt = !string.IsNullOrEmpty(cwAccum) ? cwAccum : txt;
                lblLiveText.Text = Tail120(liveTxt);

                string curLast = lblLastText.Text;
                if (curLast == "—" || string.IsNullOrEmpty(curLast) || curLast == "(waiting for Morse beacon)" || curLast == "(waiting for Morse)")
                {
                    lblLastText.Text = txt;
                }
                SetState("RECEIVING", Color.FromArgb(180, 83, 9));
                ExtractAndDisplayTelemetry(txt, false);
            }
            NotifyMainBanner();
        }

        private void ProcessSingleLine(string line)
        {
            line = line.Trim();

            // 1. JSON Telemetry (matching gs_communicator.py: CWRX, CWSIG, CWCAR, CWCHAR)
            if (line.IndexOf('{') >= 0 && line.EndsWith("}"))
            {
                if (line.Contains("\"CWRX\""))
                {
                    Match m = Regex.Match(line, "\"text\"\\s*:\\s*\"([^\"]*)\"");
                    if (m.Success)
                    {
                        cwJustReceivedCwrx = true;
                        cwReadyForNewBeacon = true;
                        HandleDecodedOrPartialCwText(m.Groups[1].Value);
                    }
                    return;
                }
                if (line.Contains("\"CWSIG\""))
                {
                    Match mOn = Regex.Match(line, "\"on\"\\s*:\\s*(\\d+)");
                    Match mRssi = Regex.Match(line, "\"rssi\"\\s*:\\s*(-?\\d+)");
                    bool on = mOn.Success && mOn.Groups[1].Value != "0";
                    if (mRssi.Success) SetRssi(int.Parse(mRssi.Groups[1].Value));
                    if (!on && !string.IsNullOrWhiteSpace(cwAccum))
                    {
                        ExtractAndDisplayTelemetry(cwAccum, false);
                        if (IsCwBeaconComplete(cwAccum))
                        {
                            lblLastText.Text = cwAccum;
                        }
                        cwJustReceivedCwrx = false;
                        cwReadyForNewBeacon = true;
                    }
                    SetState(on ? "CARRIER" : "IDLE", on ? Color.FromArgb(21, 128, 61) : Color.FromArgb(51, 65, 85));
                    return;
                }
                if (line.Contains("\"CWCAR\""))
                {
                    Match mRssi = Regex.Match(line, "\"rssi\"\\s*:\\s*(-?\\d+)");
                    if (IsCwBeaconComplete(cwAccum))
                    {
                        lblLastText.Text = cwAccum;
                    }
                    cwAccum = "";
                    cwJustReceivedCwrx = false;
                    cwReadyForNewBeacon = false;
                    if (mRssi.Success) SetRssi(int.Parse(mRssi.Groups[1].Value));
                    SetState("CARRIER", Color.FromArgb(21, 128, 61));
                    return;
                }
                if (line.Contains("\"CWCHAR\""))
                {
                    Match mCh = Regex.Match(line, "\"ch\"\\s*:\\s*\"([^\"]*)\"");
                    if (mCh.Success)
                    {
                        string ch = mCh.Groups[1].Value;
                        if (cwReadyForNewBeacon)
                        {
                            if (IsCwBeaconComplete(cwAccum))
                            {
                                lblLastText.Text = cwAccum;
                            }
                            cwAccum = "";
                            cwReadyForNewBeacon = false;
                            cwJustReceivedCwrx = false;
                        }
                        string cur = cwAccum ?? "";
                        string curLive = lblLiveText.Text ?? "";
                        if (curLive.StartsWith("[") || curLive.StartsWith("(") || curLive.IndexOf("waiting", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (string.IsNullOrEmpty(cwAccum)) cur = "";
                        }
                        if (cwJustReceivedCwrx && ch != " " && !string.IsNullOrEmpty(cur) && !cur.EndsWith(" "))
                        {
                            // Preserve word gap when trailing WdtRst digits arrive right after an early CWRX flush
                            cur += " ";
                        }
                        cwJustReceivedCwrx = false;
                        if (ch == " " && (string.IsNullOrEmpty(cur) || cur.EndsWith(" ")))
                        {
                            // skip duplicate space
                        }
                        else
                        {
                            cur += ch;
                        }
                        cwAccum = cur;
                        lblLiveText.Text = Tail120(cur);
                        SetState("KEYING", Color.FromArgb(180, 83, 9));
                        ExtractAndDisplayTelemetry(cur, false);
                        if (IsCwBeaconComplete(cur))
                        {
                            lblLastText.Text = cur;
                        }
                        NotifyMainBanner();
                    }
                    return;
                }
            }

            // 2. Structured log formats (matching gs_communicator.py)
            if (line.Contains("[CW DECODED]"))
            {
                string txt = line.Substring(line.IndexOf("[CW DECODED]") + "[CW DECODED]".Length).Trim();
                HandleDecodedOrPartialCwText(txt);
                return;
            }

            if (line.Contains("[CW] Carrier detected"))
            {
                Match m = Regex.Match(line, @"RSSI\s+(-?\d+)");
                if (m.Success) SetRssi(int.Parse(m.Groups[1].Value));
                SetState("CARRIER", Color.FromArgb(21, 128, 61));
                return;
            }

            if (line.Contains("[CW] Tuning carrier"))
            {
                Match m = Regex.Match(line, @"RSSI\s+(-?\d+)");
                if (IsCwBeaconComplete(cwAccum))
                {
                    lblLastText.Text = cwAccum;
                }
                if (m.Success) SetRssi(int.Parse(m.Groups[1].Value));
                SetState("CARRIER", Color.FromArgb(21, 128, 61));
                return;
            }

            if (line.Contains("[CW TLM-1]"))
            {
                Match mBatv = Regex.Match(line, @"BatV=([\d\.\-]+)V");
                Match mSolv = Regex.Match(line, @"SolV=([\d\.\-]+)V");
                Match mAntt = Regex.Match(line, @"AntT=([\d\.\-]+)C");
                Match mBatt = Regex.Match(line, @"BatT=([\d\.\-]+)C");
                Match mBpbt = Regex.Match(line, @"BPBT=([\d\.\-]+)C");

                if (mBatv.Success) txtBatV.Text = mBatv.Groups[1].Value + " V";
                if (mSolv.Success) txtSolV.Text = mSolv.Groups[1].Value + " V";
                if (mAntt.Success) txtAntT.Text = mAntt.Groups[1].Value + " °C";
                if (mBatt.Success) txtBatT.Text = mBatt.Groups[1].Value + " °C";
                if (mBpbt.Success) txtBpbt.Text = mBpbt.Groups[1].Value + " °C";

                SetState("DECODED", Color.FromArgb(21, 128, 61));
                return;
            }

            if (line.Contains("[CW TLM-2]"))
            {
                Match m3v3 = Regex.Match(line, @"3V3I=([\d\.\-]+)A");
                Match mSoli = Regex.Match(line, @"SolI=([\d\.\-]+)A");
                Match mBati = Regex.Match(line, @"BatI=([\d\.\-]+)A");
                Match mF1 = Regex.Match(line, @"F1=([\d\-]+)");
                Match mF2 = Regex.Match(line, @"F2=([\d\-]+)");
                Match mWdt = Regex.Match(line, @"WDT=([\d\-]+)");

                if (m3v3.Success) txtI3v3.Text = m3v3.Groups[1].Value + " A";
                if (mSoli.Success) txtSolI.Text = mSoli.Groups[1].Value + " A";
                if (mBati.Success) txtBatI.Text = mBati.Groups[1].Value + " A";
                if (mF1.Success) txtFlag1.Text = mF1.Groups[1].Value;
                if (mF2.Success) txtFlag2.Text = mF2.Groups[1].Value;
                if (mWdt.Success) txtWdtRst.Text = mWdt.Groups[1].Value;

                SetState("DECODED", Color.FromArgb(21, 128, 61));
                return;
            }

            // 3. Raw Morse text beacon or dots and dashes
            ExtractAndDisplayTelemetry(line, true);
        }

        public static bool IsCwBeaconComplete(string txt)
        {
            if (string.IsNullOrWhiteSpace(txt)) return false;
            string clean = txt.Trim();
            string[] tokens = clean.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            int vCount = 0, cCount = 0, aCount = 0, numCount = 0;
            foreach (var tok in tokens)
            {
                if (tok.IndexOf('V') >= 0 || tok.IndexOf('v') >= 0) vCount++;
                if (tok.IndexOf('C') >= 0 || tok.IndexOf('c') >= 0) cCount++;
                if (tok.IndexOf('A') >= 0 || tok.IndexOf('a') >= 0) aCount++;
                if (double.TryParse(tok, System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture, out _))
                {
                    numCount++;
                }
            }

            // Legacy CW1: 2 voltages ('V') + 3 temperatures ('C')
            if (vCount >= 2 && cCount >= 3) return true;
            // Latest unitless CW1 (4 int values: BatVx100 SolVx100 AntT_int BatT_int, or 2 dec + 2 int),
            // Legacy CW1/CW2 (5 values with decimals), or latest CW2 (6 int values: I3V3mA SolImA BatImA F1 F2 WDT)
            if (numCount >= 4)
            {
                var nt = new List<string>();
                foreach (var tok in tokens)
                {
                    if (double.TryParse(tok, System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out _))
                    {
                        nt.Add(tok);
                    }
                }
                if (nt.Count == 4 && !nt[2].Contains(".") && !nt[3].Contains(".") &&
                    ((!nt[0].Contains(".") && !nt[1].Contains(".")) ||
                     (nt[0].Contains(".") && nt[1].Contains("."))))
                {
                    return true;
                }
                if (nt.Count >= 6) return true;
                if (nt.Count == 5 && nt[0].Contains(".") && nt[1].Contains(".")) return true;
            }
            // Legacy CW2: callsign + 3 currents ('A') + 2 status flags
            if (aCount >= 3 && tokens.Length >= 6) return true;

            if (tokens.Length >= 6 && (clean.Contains("9N2SJ") || clean.Contains("9NS2S2") || clean.Contains("NEPAL") || clean.Contains("S2S"))) return true;
            return false;
        }

        public void ExtractAndDisplayTelemetry(string text, bool updateBannerState = true)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            // Check if text is dots and dashes (e.g. "... --- ...")
            if (Regex.IsMatch(text, @"^[.\-\s/]+$") && text.Contains(".") && text.Contains("-"))
            {
                string converted = DecodeMorseStringToAscii(text);
                if (!string.IsNullOrWhiteSpace(converted))
                {
                    rTBoxCwLog.AppendText($"[MORSE DECODED] {converted}" + Environment.NewLine);
                    text = converted;
                }
            }

            string[] tokens = text.Split(new char[] { ' ', '\t', ',', '|' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) return;

            var voltages = new List<string>();
            var temps = new List<string>();
            var currents = new List<string>();
            var numbers = new List<string>();

            foreach (var tok in tokens)
            {
                Match mv = Regex.Match(tok, @"^([\d\.\-]+)[Vv]$");
                if (mv.Success) { voltages.Add(mv.Groups[1].Value); continue; }

                Match mt = Regex.Match(tok, @"^([\d\.\-]+)[Cc]$");
                if (mt.Success) { temps.Add(mt.Groups[1].Value); continue; }

                Match ma = Regex.Match(tok, @"^([\d\.\-]+)[Aa]$");
                if (ma.Success) { currents.Add(ma.Groups[1].Value); continue; }

                double dummy;
                if (double.TryParse(tok, out dummy))
                {
                    numbers.Add(tok);
                }
            }

            // Unitless CW1 vs CW2 classification (supports latest AND legacy formats):
            //   New CW1 int (4 int tokens): BatVx100 SolVx100 AntT(int) BatT(int) e.g. "348 0 20 0"
            //   Prev CW1 (4 tokens): BatV SolV AntT(int) BatT(int)                e.g. "3.87 0.00 20 0"
            //   Legacy CW1 (5 tokens): BatV SolV AntT BatT BPBT
            //   New CW2 mA (6 int tokens): I3V3mA SolImA BatImA F1 F2 WDT         e.g. "70 0 130 1 1 29"
            //   Legacy CW2 A (6 tokens): I3V3 SolI BatI F1 F2 WDT                 e.g. "0.07 0.00 0.13 1 1 29"
            //   Legacy CW2 A (5 tokens): I3V3 SolI BatI F1 F2
            bool currentsAreMa = false;
            if (voltages.Count == 0 && temps.Count == 0 && currents.Count == 0 && numbers.Count >= 4)
            {
                bool hasFirst3Decimals = numbers[0].Contains(".") && numbers[1].Contains(".") && numbers[2].Contains(".");
                bool allFirst6Ints = numbers.Count >= 6 &&
                                     !numbers[0].Contains(".") && !numbers[1].Contains(".") && !numbers[2].Contains(".") &&
                                     !numbers[3].Contains(".") && !numbers[4].Contains(".") && !numbers[5].Contains(".");
                bool isNewCw2Dec = numbers.Count >= 6 && hasFirst3Decimals &&
                                   !numbers[3].Contains(".") && !numbers[4].Contains(".") && !numbers[5].Contains(".");
                bool isLegacyCw2 = numbers.Count == 5 && hasFirst3Decimals &&
                                   !numbers[3].Contains(".") && !numbers[4].Contains(".");
                bool isNewCw1Int = numbers.Count == 4 &&
                                   !numbers[0].Contains(".") && !numbers[1].Contains(".") &&
                                   !numbers[2].Contains(".") && !numbers[3].Contains(".");
                bool isNewCw1 = numbers.Count == 4 && numbers[0].Contains(".") && numbers[1].Contains(".") &&
                                !numbers[2].Contains(".") && !numbers[3].Contains(".");

                if (allFirst6Ints)
                {
                    currentsAreMa = true;
                    currents.Add(numbers[0]);
                    currents.Add(numbers[1]);
                    currents.Add(numbers[2]);
                    string f1 = numbers[3];
                    string f2 = numbers[4];
                    string wdt = numbers[5];
                    numbers.Clear();
                    numbers.Add(f1);
                    numbers.Add(f2);
                    numbers.Add(wdt);
                }
                else if (isNewCw2Dec)
                {
                    currents.Add(numbers[0]);
                    currents.Add(numbers[1]);
                    currents.Add(numbers[2]);
                    string f1 = numbers[3];
                    string f2 = numbers[4];
                    string wdt = numbers[5];
                    numbers.Clear();
                    numbers.Add(f1);
                    numbers.Add(f2);
                    numbers.Add(wdt);
                }
                else if (isLegacyCw2)
                {
                    currents.Add(numbers[0]);
                    currents.Add(numbers[1]);
                    currents.Add(numbers[2]);
                    string f1 = numbers[3];
                    string f2 = numbers[4];
                    numbers.Clear();
                    numbers.Add(f1);
                    numbers.Add(f2);
                }
                else if (isNewCw1Int)
                {
                    double bv = 0, sv = 0;
                    double.TryParse(numbers[0], System.Globalization.NumberStyles.Integer,
                                    System.Globalization.CultureInfo.InvariantCulture, out bv);
                    double.TryParse(numbers[1], System.Globalization.NumberStyles.Integer,
                                    System.Globalization.CultureInfo.InvariantCulture, out sv);
                    voltages.Add((bv / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                    voltages.Add((sv / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                    temps.Add(numbers[2]);
                    temps.Add(numbers[3]);
                }
                else if (isNewCw1)
                {
                    voltages.Add(numbers[0]);
                    voltages.Add(numbers[1]);
                    temps.Add(numbers[2]);
                    temps.Add(numbers[3]);
                }
                else if (numbers.Count >= 5 && numbers[0].Contains(".") && numbers[1].Contains("."))
                {
                    voltages.Add(numbers[0]);
                    voltages.Add(numbers[1]);
                    temps.Add(numbers[2]);
                    temps.Add(numbers[3]);
                    temps.Add(numbers[4]);
                }
            }

            if (voltages.Count >= 1) txtBatV.Text = voltages[0] + " V";
            if (voltages.Count >= 2) txtSolV.Text = voltages[1] + " V";
            if (voltages.Count >= 3) txtSolV.Text += $" (V3={voltages[2]})";

            if (temps.Count >= 1) txtAntT.Text = temps[0] + " °C";
            if (temps.Count >= 2) txtBatT.Text = temps[1] + " °C";
            if (temps.Count >= 3) txtBpbt.Text = temps[2] + " °C";
            else if (temps.Count >= 2) txtBpbt.Text = "N/A";

            // CW-2: Currents (mA for new integer CW2, A for legacy decimal/unit-tagged CW2)
            string currUnit = currentsAreMa ? " mA" : " A";
            if (currents.Count >= 1) txtI3v3.Text = currents[0] + currUnit;
            if (currents.Count >= 2) txtSolI.Text = currents[1] + currUnit;
            if (currents.Count >= 3) txtBatI.Text = currents[2] + currUnit;

            // Status numbers (Flag1 = 24h reset, Flag2 = Ant deploy, WDT = WDT reset count)
            if (currents.Count >= 2 && numbers.Count >= 1)
            {
                txtFlag1.Text = numbers[0];
                if (numbers.Count >= 3)
                {
                    txtFlag2.Text = numbers[1];
                    txtWdtRst.Text = numbers[2];
                }
                else if (numbers.Count == 2)
                {
                    txtFlag2.Text = numbers[1];
                    txtWdtRst.Text = "--";
                }
            }

            if (updateBannerState && (voltages.Count > 0 || temps.Count > 0 || currents.Count > 0))
            {
                cwAccum = text.Trim();
                lblLiveText.Text = text.Trim();
                lblLastText.Text = text.Trim();
                SetState("DECODED", Color.FromArgb(21, 128, 61));
            }
        }

        public static string DecodeMorseStringToAscii(string morse)
        {
            var sb = new StringBuilder();
            string[] words = morse.Split(new string[] { "  ", " / " }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var word in words)
            {
                string[] letters = word.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var letter in letters)
                {
                    if (MorseToChar.ContainsKey(letter))
                    {
                        sb.Append(MorseToChar[letter]);
                    }
                    else
                    {
                        sb.Append('?');
                    }
                }
                sb.Append(' ');
            }
            return sb.ToString().Trim();
        }

        private void btnDecode_Click(object sender, EventArgs e)
        {
            string content = rTBoxCwLog.Text;
            if (string.IsNullOrWhiteSpace(content))
            {
                MessageBox.Show("Please paste CW serial logs, Morse dots/dashes, or beacon text into the log window.",
                                "Input Empty", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string[] lines = content.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int decodedLines = 0;
            foreach (var line in lines)
            {
                ProcessSingleLine(line);
                decodedLines++;
            }

            MessageBox.Show($"Processed {decodedLines} line(s).\nTelemetry cards updated.",
                            "CW Decode Finished", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void btnExport_Click(object sender, EventArgs e)
        {
            try
            {
                string storageDir = operationMain.ResolveStorageDir("CW_DETAILS");
                string filePath = Path.Combine(storageDir, $"CW_Beacon_Data_{DateTime.UtcNow:yyyyMMdd_HHmmss}.xlsx");

                var beacons = new List<CwBeaconRecord>();
                var rawLines = new List<string>();
                int? lastRssi = null;
                DateTime now = DateTime.UtcNow;
                string prevTxt = "";
                var trailingAfterCwrx = new StringBuilder();
                bool collectTrailing = false;

                foreach (string raw in rTBoxCwLog.Lines)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string line = raw.Trim();
                    rawLines.Add(line);

                    Match mRssi = Regex.Match(line, "\"rssi\"\\s*:\\s*(-?\\d+)");
                    if (!mRssi.Success) mRssi = Regex.Match(line, @"RSSI\s+(-?\d+)");
                    if (mRssi.Success && int.TryParse(mRssi.Groups[1].Value, out int rv)) lastRssi = rv;

                    if (line.Contains("\"CWCHAR\"") && collectTrailing && beacons.Count > 0)
                    {
                        Match mCh = Regex.Match(line, "\"ch\"\\s*:\\s*\"([^\"]*)\"");
                        if (mCh.Success)
                        {
                            string ch = mCh.Groups[1].Value;
                            if (!string.IsNullOrEmpty(ch))
                            {
                                trailingAfterCwrx.Append(ch);
                                var lastRec = beacons[beacons.Count - 1];
                                string merged = (prevTxt + " " + trailingAfterCwrx.ToString().Trim()).Trim();
                                var reparsed = GsExcelLogger.ParseCwTextToRecord(merged, lastRec.TimestampUtc, now, null, lastRssi, lastRec.Index);
                                beacons[beacons.Count - 1] = reparsed;
                            }
                        }
                        continue;
                    }
                    if (line.Contains("\"CWCAR\"") || (line.Contains("\"CWSIG\"") && line.Contains("\"on\":0")))
                    {
                        collectTrailing = false;
                        trailingAfterCwrx.Clear();
                        continue;
                    }

                    string decodedTxt = null;
                    if (line.Contains("\"CWRX\""))
                    {
                        Match m = Regex.Match(line, "\"text\"\\s*:\\s*\"([^\"]*)\"");
                        if (m.Success) decodedTxt = m.Groups[1].Value.Trim();
                    }
                    else if (line.Contains("[CW DECODED]"))
                    {
                        decodedTxt = line.Substring(line.IndexOf("[CW DECODED]") + "[CW DECODED]".Length).Trim();
                    }
                    else if (line.Contains("[CW TLM-1]") || line.Contains("[CW TLM-2]"))
                    {
                        decodedTxt = line;
                    }
                    else if (!line.StartsWith("{") && !line.StartsWith("[CW]") &&
                             (line.Contains("9N2SJ") || line.Contains("9NS2S2") || line.Contains("NEPAL") || Regex.IsMatch(line, @"\d+(\.\d+)?[VvCcAa]\b")))
                    {
                        decodedTxt = line;
                    }

                    if (!string.IsNullOrWhiteSpace(decodedTxt) && !string.Equals(decodedTxt, prevTxt, StringComparison.OrdinalIgnoreCase))
                    {
                        prevTxt = decodedTxt;
                        trailingAfterCwrx.Clear();
                        var rec = GsExcelLogger.ParseCwTextToRecord(decodedTxt, now, now, null, lastRssi, beacons.Count + 1);
                        beacons.Add(rec);
                        collectTrailing = (rec.CwType == "CW-2 (I/Flags)" && !rec.WdtRst.HasValue);
                    }
                }

                // Fallback: if cards have current values but log had no matching full line
                if (beacons.Count == 0 && !string.IsNullOrWhiteSpace(lblLastText.Text) && lblLastText.Text != "—")
                {
                    beacons.Add(GsExcelLogger.ParseCwTextToRecord(lblLastText.Text, now, now, null, lastRssi, 1));
                }

                GsExcelLogger.WriteCwBeaconExcel(filePath, beacons, rawLines);

                DialogResult dr = MessageBox.Show(
                    $"CW Beacon Telemetry ({beacons.Count} record(s)) saved to Excel:\n{filePath}\n\nOpen Excel file now?",
                    "CW Excel Export Successful",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information);
                if (dr == DialogResult.Yes)
                {
                    Process.Start(new ProcessStartInfo { FileName = filePath, UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Excel export failed: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
