using Microsoft.Data.SqlClient;
using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Collections.Generic;

class Program
{
    static void Main()
    {
        string iniPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.ini");
        if (!File.Exists(iniPath))
        {
            File.WriteAllText(iniPath,
@"[Database]
UserId=
Password=

[Other]
Supplier=");
            Console.WriteLine("Created default config.ini. Fill in UserId, Password, and Supplier, then rerun the program.");
            return;
        }

        var config = ParseIni(iniPath);

        if (!config.TryGetValue("Database:UserId", out string userId) || string.IsNullOrWhiteSpace(userId) ||
            !config.TryGetValue("Database:Password", out string password) || string.IsNullOrWhiteSpace(password))
        {
            Console.WriteLine("Database credentials missing in config.ini. Fill in UserId and Password.");
            return;
        }

        if (!config.TryGetValue("Other:Supplier", out string supplier) || string.IsNullOrWhiteSpace(supplier))
        {
            Console.WriteLine("Supplier missing in config.ini. Fill in Supplier under [Other].");
            return;
        }

        Console.WriteLine("Connecting to SQL Server...");

        string localBaseIp = null;
        var host = Dns.GetHostEntry(Dns.GetHostName());
        foreach (var ip in host.AddressList)
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString().StartsWith("10."))
            {
                string[] parts = ip.ToString().Split('.');
                if (parts.Length == 4)
                {
                    localBaseIp = $"{parts[0]}.{parts[1]}.{parts[2]}.1";
                    break;
                }
            }
        }

        if (localBaseIp == null)
        {
            Console.WriteLine("Could not detect SPAR IP.");
            return;
        }

        string connectionString = $"Server={localBaseIp}\\SIGMA;Database=DW220sDB;User Id={userId};Password={password};Encrypt=False;MultipleActiveResultSets=True;";

        using (SqlConnection conn = new SqlConnection(connectionString))
        {
            try
            {
                conn.Open();
                Console.WriteLine("Connected successfully.\n");
            }
            catch (Exception ex)
            {
                Console.WriteLine("Connection failed: " + ex.Message);
                return;
            }

            Console.Write("Enter GRV Book Number: ");
            string input = Console.ReadLine();
            if (!double.TryParse(input, out double grvBookNo))
            {
                Console.WriteLine("Invalid GRV number.");
                return;
            }

            string grvQuery = "SELECT dAuftrNr, dSumMw FROM DBO.DBAufK WHERE dWeNr = @grvBookNo";
            double dAuftrNr = 0;
            double vatValue = 0;

            using (SqlCommand grvCmd = new SqlCommand(grvQuery, conn))
            {
                grvCmd.Parameters.AddWithValue("@grvBookNo", grvBookNo);
                using (SqlDataReader grvReader = grvCmd.ExecuteReader())
                {
                    if (!grvReader.Read())
                    {
                        Console.WriteLine("GRV not found.");
                        return;
                    }

                    dAuftrNr = Convert.ToDouble(grvReader["dAuftrNr"]);
                    vatValue = Convert.ToDouble(grvReader["dSumMw"]);
                }
            }

            string fileName = $"GRV_{grvBookNo}.txt";
            using (StreamWriter writer = new StreamWriter(fileName, false))
            {
                string productsQuery = "SELECT dArtNr, dEK, siBEH, dWeMg1 FROM DBO.DBAufP WHERE dAuftrNr = @dAuftrNr";
                using (SqlCommand prodCmd = new SqlCommand(productsQuery, conn))
                {
                    prodCmd.Parameters.AddWithValue("@dAuftrNr", dAuftrNr);
                    using (SqlDataReader readerAufP = prodCmd.ExecuteReader())
                    {
                        double totalCost = 0;

                        while (readerAufP.Read())
                        {
                            double dArtNr = Convert.ToDouble(readerAufP["dArtNr"]);
                            double dEK = Convert.ToDouble(readerAufP["dEK"]);
                            double siBEH = Convert.ToDouble(readerAufP["siBEH"]);
                            double dWeMg1 = Convert.ToDouble(readerAufP["dWeMg1"]);

                            if (siBEH == 0)
                                siBEH = 1;

                            double packs = dWeMg1 / siBEH;
                            double costPerUnit = dEK / siBEH;
                            double lineTotal = packs * dEK;
                            totalCost += lineTotal;

                            string description = GetDescription(conn, dArtNr);
                            string barcode = GetBarcode(conn, dArtNr);

                            string qtyClean = Math.Abs(dWeMg1).ToString("0.###", CultureInfo.InvariantCulture);

                            writer.WriteLine($"{grvBookNo},{supplier},{barcode},{description},{qtyClean},{costPerUnit.ToString("F2", CultureInfo.InvariantCulture)}");
                        }

                        Console.WriteLine($"✅ Export complete: {fileName}");
                        Console.WriteLine($"Total CP: R{totalCost:F2}");
                        Console.WriteLine($"VAT Value: R{vatValue:F2}");
                        Console.WriteLine($"🧾 Total: R{(totalCost + vatValue):F2}");
                    }
                }
            }
        }

        Console.WriteLine("\nPress Enter to exit...");
        Console.ReadLine();
    }

    static string GetDescription(SqlConnection conn, double artNr)
    {
        string query = "SELECT cBEZ FROM DBO.DBARTS WHERE dArtNr = @artNr";
        using (SqlCommand cmd = new SqlCommand(query, conn))
        {
            cmd.Parameters.AddWithValue("@artNr", artNr);
            object result = cmd.ExecuteScalar();
            return result == null ? "(No description)" : result.ToString().Trim();
        }
    }

    static string GetBarcode(SqlConnection conn, double artNr)
    {
        string query = @"
            SELECT TOP 1 dPluNr
            FROM dbo.DBTZBA
            WHERE dArtNr = @artNr AND dPluNr <> 0
            ORDER BY dtDatum DESC";

        using (var cmd = new SqlCommand(query, conn))
        {
            cmd.Parameters.AddWithValue("@artNr", artNr);
            object result = cmd.ExecuteScalar();
            return result == null ? "0" : result.ToString().Trim();
        }
    }

    static Dictionary<string, string> ParseIni(string path)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        foreach (var rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(";") || line.StartsWith("#"))
                continue;

            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                section = line.Substring(1, line.Length - 2);
            }
            else
            {
                int eq = line.IndexOf('=');
                if (eq > 0)
                {
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    dict[$"{section}:{key}"] = val;
                }
            }
        }
        return dict;
    }
}
