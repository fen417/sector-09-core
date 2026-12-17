// Only installed by the offline test harness in a fresh temporary directory.
if (File.Exists("probe.fixture"))
    File.WriteAllText("probe.ran", Environment.CurrentDirectory);
