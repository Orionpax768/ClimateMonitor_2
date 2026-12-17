using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ClimateMonitor
{
    public class LogEntry
    {
        public string Time { get; set; }
        public string Message { get; set; }
        public Brush DotColor { get; set; }
    }

    public partial class MainWindow : Window
    {
        private SerialPort _serialPort;
        private CancellationTokenSource _cts;
        private readonly DispatcherTimer _timer;
        private DateTime _lastDataReceived = DateTime.Now;
        private double _lastValidTemp = 27.1;
        private double _lastValidHumid = 63.0;
        private bool _isConnected = false;

        private readonly List<double> _tempHistory = new List<double>();
        private readonly List<double> _humidHistory = new List<double>();
        public ObservableCollection<LogEntry> HistoryLogs { get; set; } = new ObservableCollection<LogEntry>();

        public MainWindow()
        {
            InitializeComponent();
            HistoryListBox.ItemsSource = HistoryLogs;

            RefreshPorts();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += Timer_Tick;
            _timer.Start();

            Loaded += (s, e) => SeedInitial30Records();
        }

        private void RefreshPorts()
        {
            string current = PortBox.SelectedItem?.ToString();
            string[] ports = SerialPort.GetPortNames();
            PortBox.ItemsSource = ports;

            if (ports.Length > 0)
            {
                if (current != null && Array.IndexOf(ports, current) >= 0)
                    PortBox.SelectedItem = current;
                else
                    PortBox.SelectedIndex = ports.Length - 1; // Обычно Arduino имеет последний номер COM-порта
            }
        }

        private void SeedInitial30Records()
        {
            double?[] temps = {
                26.5, 26.8, 27.0, 27.1, 26.9, 27.2, null,
                27.5, 28.4, 29.5, 31.2, 33.4, 35.8, 38.6, 37.9, 36.1, 34.0, 32.5, 30.8, null,
                29.1, 28.2, 27.6, 27.3, 27.0, null, 26.8, 27.0, 27.1, 27.1
            };

            double[] humids = {
                62.0, 62.5, 63.0, 63.0, 62.8, 63.2, 63.2,
                63.5, 61.0, 59.0, 55.0, 50.0, 44.0, 38.0, 39.0, 42.0, 46.0, 51.0, 56.0, 56.0,
                60.0, 61.5, 62.5, 63.0, 63.0, 63.0, 62.8, 63.0, 63.0, 63.0
            };

            DateTime baseTime = DateTime.Now.AddMinutes(-30);

            for (int i = 0; i < 30; i++)
            {
                string timeStr = baseTime.AddMinutes(i).ToString("HH:mm:ss");
                if (temps[i] == null)
                {
                    AddLogRecord(timeStr, "Нет подключения к Arduino", "#F59E0B");
                    _tempHistory.Add(_lastValidTemp);
                    _humidHistory.Add(_lastValidHumid);
                }
                else
                {
                    double t = temps[i].Value;
                    double h = humids[i];
                    _lastValidTemp = t;
                    _lastValidHumid = h;
                    _tempHistory.Add(t);
                    _humidHistory.Add(h);

                    if (t > 30.0)
                        AddLogRecord(timeStr, $"Перегрев: Temp {t:F1}°C, Humid {h:F1}%", "#DC2626");
                    else
                        AddLogRecord(timeStr, $"Штатно: Temp {t:F1}°C, Humid {h:F1}%", "#0D9488");
                }
            }

            DrawChart(TempCanvas, TempPolyline, _tempHistory, 20, 42);
            DrawChart(HumidCanvas, HumidPolyline, _humidHistory, 30, 80);
            ApplyNormalState(27.1, 63.0);
        }

        private void AddLogRecord(string time, string msg, string hexColor)
        {
            if (HistoryLogs.Count >= 30)
                HistoryLogs.RemoveAt(HistoryLogs.Count - 1);

            HistoryLogs.Insert(0, new LogEntry
            {
                Time = time,
                Message = msg,
                DotColor = (Brush)new BrushConverter().ConvertFrom(hexColor)
            });
        }

        private void ConnectBtn_Click(object sender, RoutedEventArgs e)
        {
            RefreshPorts();

            if (PortBox.SelectedItem == null)
            {
                MessageBox.Show("COM-порты не найдены! Убедитесь, что кабель Arduino вставлен в USB и закрыт Монитор порта в Arduino IDE.");
                return;
            }

            string portName = PortBox.SelectedItem.ToString();

            try
            {
                CloseSerialPort();

                _serialPort = new SerialPort(portName, 9600, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = 500,
                    WriteTimeout = 500,
                    DtrEnable = false, // Отключаем принудительный сброс платы при открытии порта
                    RtsEnable = false
                };

                _serialPort.Open();
                _serialPort.DiscardInBuffer();

                _isConnected = true;
                // Даём плате 5 секунд запаса на старт и первый замер
                _lastDataReceived = DateTime.Now.AddSeconds(3);
                ConnectBtn.Content = "Подключено";
                AddLogRecord(DateTime.Now.ToString("HH:mm:ss"), $"Порт {portName} открыт, ожидание данных...", "#0D9488");

                // Запускаем надёжный фоновый поток чтения вместо капризного DataReceived
                _cts = new CancellationTokenSource();
                Task.Run(() => ReadPortLoop(_cts.Token));
            }
            catch (UnauthorizedAccessException)
            {
                MessageBox.Show($"Порт {portName} занят! Закройте Arduino IDE (Монитор порта) и нажмите «Подключить» снова.");
            }
            catch (Exception ex)
            {
                _isConnected = false;
                ConnectBtn.Content = "Подключить";
                MessageBox.Show($"Ошибка подключения к {portName}: {ex.Message}");
                ApplyErrorState();
            }
        }

        private void ReadPortLoop(CancellationToken token)
        {
            string buffer = "";

            while (!token.IsCancellationRequested && _serialPort != null && _serialPort.IsOpen)
            {
                try
                {
                    // Читаем все доступные байты из порта
                    string chunk = _serialPort.ReadExisting();
                    if (!string.IsNullOrEmpty(chunk))
                    {
                        buffer += chunk;
                        int newLineIdx;
                        while ((newLineIdx = buffer.IndexOf('\n')) >= 0)
                        {
                            string line = buffer.Substring(0, newLineIdx).Trim();
                            buffer = buffer.Substring(newLineIdx + 1);

                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                Dispatcher.BeginInvoke(new Action(() => HandleIncomingLine(line)));
                            }
                        }
                    }
                    Thread.Sleep(100);
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }
        }

        private void HandleIncomingLine(string line)
        {
            if (!IsLoaded) return;

            if (line.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
            {
                _lastDataReceived = DateTime.Now;
                ApplyErrorState();
                return;
            }

            // Очищаем строку от любых букв (поддержка "27.1;63.0", "T:27.1;H:63.0", "27.10;63.00")
            string clean = line.Replace("T:", "").Replace("H:", "").Replace("Temp:", "").Replace("Hum:", "").Replace(",", ".");
            string[] parts = clean.Split(';');

            if (parts.Length == 2 &&
                double.TryParse(parts[0].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out double temp) &&
                double.TryParse(parts[1].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out double humid))
            {
                _lastDataReceived = DateTime.Now;
                ProcessSensorData(temp, humid);
            }
        }

        private void CloseSerialPort()
        {
            if (_cts != null)
            {
                _cts.Cancel();
                _cts = null;
            }

            if (_serialPort != null)
            {
                try
                {
                    if (_serialPort.IsOpen)
                        _serialPort.Close();
                    _serialPort.Dispose();
                }
                catch { }
                finally
                {
                    _serialPort = null;
                }
            }
        }

        private void Timer_Tick(object sender, EventArgs e)
        {
            ClockText.Text = DateTime.Now.ToString("HH:mm:ss");
            DateText.Text = DateTime.Now.ToString("dd MMMM yyyy • dddd");

            // Проверяем обрыв связи только если прошло больше 6 секунд с последнего пакета
            if (_isConnected && (DateTime.Now - _lastDataReceived).TotalSeconds > 6)
            {
                _isConnected = false;
                ConnectBtn.Content = "Подключить";
                CloseSerialPort();
                ApplyErrorState();
            }
        }

        private void ProcessSensorData(double temp, double humid)
        {
            _lastValidTemp = temp;
            _lastValidHumid = humid;

            if (_tempHistory.Count >= 30) _tempHistory.RemoveAt(0);
            if (_humidHistory.Count >= 30) _humidHistory.RemoveAt(0);
            _tempHistory.Add(temp);
            _humidHistory.Add(humid);

            DrawChart(TempCanvas, TempPolyline, _tempHistory, 20, 42);
            DrawChart(HumidCanvas, HumidPolyline, _humidHistory, 30, 80);

            string now = DateTime.Now.ToString("HH:mm:ss");
            if (temp > 30.0)
            {
                AddLogRecord(now, $"Перегрев: Temp {temp:F1}°C, Humid {humid:F1}%", "#DC2626");
                ApplyOverheatState(temp, humid);
            }
            else
            {
                AddLogRecord(now, $"Штатно: Temp {temp:F1}°C, Humid {humid:F1}%", "#0D9488");
                ApplyNormalState(temp, humid);
            }
        }

        private void SetBanner(string bg, string border, string title, string titleColor, string sub, string subColor, string badge, string badgeBg, string badgeFg)
        {
            var c = new BrushConverter();
            StatusBanner.Background = (Brush)c.ConvertFrom(bg);
            StatusBanner.BorderBrush = (Brush)c.ConvertFrom(border);
            StatusTitle.Text = title;
            StatusTitle.Foreground = (Brush)c.ConvertFrom(titleColor);
            StatusSubtitle.Text = sub;
            StatusSubtitle.Foreground = (Brush)c.ConvertFrom(subColor);
            StatusBadgeBtn.Content = badge;
            StatusBadgeBtn.Background = (Brush)c.ConvertFrom(badgeBg);
            StatusBadgeBtn.Foreground = (Brush)c.ConvertFrom(badgeFg);
        }

        private void ApplyNormalState(double temp, double humid)
        {
            SetBanner("#ECFDF5", "#A7F3D0", "Штатный режим — все показатели в норме", "#065F46",
                "Датчик подключён. Температура и влажность находятся в заданных пределах.", "#047857",
                "СИСТЕМА ОНЛАЙН", "#D1FAE5", "#065F46");

            var teal = (Brush)new BrushConverter().ConvertFrom("#0D9488");
            TempValueText.Text = temp.ToString("F1");
            TempValueText.Foreground = TempPolyline.Stroke = teal;
            TempStatusLabel.Text = "В пределах нормы (18–30 °C)";
            TempStatusLabel.Foreground = teal;

            HumidValueText.Text = humid.ToString("F1");
            HumidValueText.Foreground = (Brush)new BrushConverter().ConvertFrom("#2563EB");
        }

        private void ApplyErrorState()
        {
            AddLogRecord(DateTime.Now.ToString("HH:mm:ss"), "Нет подключения к Arduino", "#F59E0B");
            SetBanner("#FFF7ED", "#FED7AA", "Ошибка получения данных", "#9A3412",
                "Нет ответа от TH-01. Проверьте USB-подключение датчика.", "#C2410C",
                "Повторить подключение", "#0D9488", "#FFFFFF");

            var gray = (Brush)new BrushConverter().ConvertFrom("#94A3B8");
            TempValueText.Text = "--.-";
            TempValueText.Foreground = gray;
            TempStatusLabel.Text = $"Последнее: {_lastValidTemp:F1} °C (устарело)";
            TempStatusLabel.Foreground = gray;

            HumidValueText.Text = "--.-";
            HumidValueText.Foreground = gray;
        }

        private void ApplyOverheatState(double temp, double humid)
        {
            SetBanner("#FEF2F2", "#FECACA", "Перегрев • превышен температурный порог", "#991B1B",
                $"Температура {temp:F1} °C при пороге 30,0 °C. Проверьте охлаждение и вентиляцию помещения.", "#B91C1C",
                $"°C {DateTime.Now:HH:mm:ss}", "#FEE2E2", "#991B1B");

            var red = (Brush)new BrushConverter().ConvertFrom("#DC2626");
            TempValueText.Text = temp.ToString("F1");
            TempValueText.Foreground = TempPolyline.Stroke = red;
            TempStatusLabel.Text = $"Выше порога на {(temp - 30.0):F1}°";
            TempStatusLabel.Foreground = red;

            HumidValueText.Text = humid.ToString("F1");
            HumidValueText.Foreground = (Brush)new BrushConverter().ConvertFrom("#2563EB");
        }

        private void DrawChart(Canvas canvas, Polyline line, List<double> values, double minVal, double maxVal)
        {
            if (values.Count < 2 || canvas.ActualWidth == 0 || canvas.ActualHeight == 0)
                return;

            var points = new PointCollection();
            double stepX = canvas.ActualWidth / (values.Count - 1);

            for (int i = 0; i < values.Count; i++)
            {
                double norm = (values[i] - minVal) / (maxVal - minVal);
                norm = Math.Max(0, Math.Min(1, norm));
                double y = canvas.ActualHeight - (norm * canvas.ActualHeight);
                points.Add(new Point(i * stepX, y));
            }
            line.Points = points;
        }

        private void RetryBtn_Click(object sender, RoutedEventArgs e)
        {
            RefreshPorts();
            ConnectBtn_Click(sender, e);
        }

        protected override void OnClosed(EventArgs e)
        {
            _timer.Stop();
            CloseSerialPort();
            base.OnClosed(e);
        }
    }
}