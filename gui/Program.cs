namespace RepoMap;

internal static class Program
{
    /// <summary>Пересоздать окно после смены темы (цвета берутся при построении).</summary>
    public static bool Reopen { get; set; }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--make-icon")
        {
            File.WriteAllBytes(args[1], AppIcon.IcoBytes());
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            Config.Load();
        }
        catch (Exception ex)
        {
            MessageBox.Show("config.env: " + ex.Message, "repo-map");
        }
        if (args.Length == 1 && args[0] == "--indexing")
        {
            // только окно фоновых индексаций (удобно, если главное окно не нужно)
            Application.Run(new IndexingForm(_ => { })
            {
                ShowInTaskbar = true,
                StartPosition = FormStartPosition.CenterScreen,
                Icon = AppIcon.Create(),
            });
            return;
        }
        do
        {
            Reopen = false;
            Application.Run(new MainForm());
        } while (Reopen);
    }
}
