using System.Text;
using Solovix.Cli;

Console.OutputEncoding = Encoding.UTF8;
var ctx = CliContext.CreateDefault();
ctx.TuiRunner = Solovix.Cli.Tui.SolovixTui.RunAsync;
return await CliApp.RunAsync(args, ctx);
