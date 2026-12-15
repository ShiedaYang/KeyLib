using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

internal static class NativeBrowserFixture
{
 [STAThread] static void Main()
 {
  Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
  string directory=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fake-vault-"+Guid.NewGuid().ToString("N"));
  Directory.CreateDirectory(directory);
  var vault=VaultSession.Open(Path.Combine(directory,"vault.softvault"),"Fake master for browser tests 42!",true);
  vault.Save(new VaultEntry{Id=Guid.NewGuid().ToString("N"),Name="浏览器假账号",User="KeyLibFakeUser42",Password="Fake_Browser42!Test",Origin="https://keylib.test:8443"});
  using(var main=new MainWindow(directory))
  {
   main.Shown+=delegate{
    var flags=BindingFlags.Instance|BindingFlags.NonPublic;
    typeof(MainWindow).GetField("vault",flags).SetValue(main,vault);
    typeof(MainWindow).GetMethod("RenderVault",flags).Invoke(main,null);
    File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture-ready.txt"),"ready");
    main.Hide();
   };
   using(var stop=new System.Windows.Forms.Timer{Interval=200})
   {
    stop.Tick+=delegate{
     if(File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture-stop")))
      typeof(MainWindow).GetMethod("ExitApplication",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(main,null);
    };
    stop.Start(); Application.Run(main);
   }
  }
 }
}