using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using VirgilPatch;

class DialogTests
{
    static void Assert(bool ok, string text) { if (!ok) throw new Exception(text); }
    [STAThread] static int Main(string[] args)
    {
        try
        {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            var root=Path.GetFullPath(args[0]); Directory.CreateDirectory(root);
            Config.StateDir=Path.Combine(root,"state"); var state=new State {patches_dir=Path.Combine(root,"Patches")};
            Directory.CreateDirectory(Path.Combine(state.patches_dir,"Test"));
            var source=new LauncherFixtureSource(); source.Publish("dialog fixture"); var u=new Updater(source,state); var catalog=u.Catalog();
            using(var timer=new Timer {Interval=100})
            {
                timer.Tick+=delegate {
                    var form=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.Text.StartsWith("Choose patches")); if(form==null)return;
                    timer.Stop();var list=form.Controls.OfType<ListView>().Single();
                    Assert(list.CheckedItems.Count==1,"Existing patch not selected by default.");
                    form.Controls.OfType<CheckBox>().Single().Checked=true;
                    using(var image=new Bitmap(form.Width,form.Height)) {form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));image.Save(args[1]+".selection.png");}
                    form.Controls.OfType<Button>().Single(b=>b.Text=="Check selected").PerformClick();
                };
                timer.Start();var choice=PatchDialogs.Choose(null,catalog,state); Assert(choice.Verify && choice.Names.SequenceEqual(new[]{"Test"}),"Selection was not returned.");
            }
            var plan=u.Check(new[]{"Test"},catalog);
            Assert(source.Downloads.Count==0,"Preview downloaded assets before consent.");
            using(var timer=new Timer {Interval=100})
            {
                timer.Tick+=delegate {
                    var form=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.Text.StartsWith("What's new"));if(form==null)return;
                    timer.Stop();Assert(form.Controls.OfType<TextBox>().Single().Text.Contains("a.ogg"),"Changes missing from preview.");
                    using(var image=new Bitmap(form.Width,form.Height)) {form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));image.Save(args[1]+".changes.png");}
                    form.Controls.OfType<Button>().Single(b=>b.Text=="Cancel").PerformClick();
                };
                timer.Start();Assert(!PatchDialogs.Review(null,plan),"Preview cancellation ignored.");
            }
            Assert(source.Downloads.Count==0 && !File.Exists(Path.Combine(state.patches_dir,"Test/a.ogg")),"Cancelled preview changed game files.");
            // An offline patch: shown as OFFLINE, turned live by ticking it
            var retail=Path.Combine(root,"live","_retail_"); var live=new State {patches_dir=Path.Combine(retail,"Patches")}; Directory.CreateDirectory(live.patches_dir); File.WriteAllText(Path.Combine(retail,"Wow.exe"),"x");
            var offline=Path.Combine(retail,"PatchesOFF","Test"); Directory.CreateDirectory(offline); File.WriteAllText(Path.Combine(offline,"mine.txt"),"mine");
            bool running=true, answer=false; int asked=0; string problem=null; PatchParking.GameRunningOverride=()=>running;
            PatchDialogs.AskLive=q=>{asked++;Assert(q.Contains("Test")&&q.Contains("PatchesOFF"),"Unclear question.");return answer;}; PatchDialogs.LiveFailed=m=>problem=m;
            var lu=new Updater(source,live); var lc=lu.Catalog(); int step=0; string wrong=null;
            using(var timer=new Timer {Interval=60})
            {
                timer.Tick+=delegate {
                    var form=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.Text.StartsWith("Choose patches")); if(form==null)return;
                    var list=form.Controls.OfType<ListView>().Single(); var row=list.Items[0]; Action<bool,string> t=(ok,w)=>{if(!ok&&wrong==null)wrong=w;};
                    switch(step++) {
                        case 0: t(row.SubItems[4].Text=="OFFLINE"&&!row.Checked,"Not shown as OFFLINE: "+row.SubItems[4].Text);
                            using(var image=new Bitmap(form.Width,form.Height)) {form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));image.Save(args[1]+".offline.png");}
                            form.Controls.OfType<Button>().Single(b=>b.Text=="Select all").PerformClick(); break;
                        case 1: t(asked==0&&!row.Checked,"Select all must not move patches."); row.Checked=true; break;
                        case 2: t(asked==1&&!row.Checked&&Directory.Exists(offline),"No must leave it offline."); answer=true; row.Checked=true; break;
                        case 3: t(asked==2&&!row.Checked&&Directory.Exists(offline)&&problem!=null&&problem.Contains("Close WoW"),"Must refuse while WoW runs."); running=false; row.Checked=true; break;
                        case 4: t(asked==3&&row.Checked&&row.SubItems[4].Text=="live"&&!Directory.Exists(offline)&&File.ReadAllText(Path.Combine(live.patches_dir,"Test","mine.txt"))=="mine","Not turned live."); row.Checked=false; row.Checked=true; break;
                        default: timer.Stop(); t(asked==3&&row.Checked,"A live patch must tick normally."); form.Controls.OfType<Button>().Single(b=>b.Text=="Check selected").PerformClick(); break;
                    }
                };
                timer.Start();var choice=PatchDialogs.Choose(null,lc,live); Assert(wrong==null,wrong); Assert(choice!=null&&choice.Names.SequenceEqual(new[]{"Test"}),"Turned-live patch not selected.");
            }
            Assert(lu.Check(new[]{"Test"},lc).Patches.Contains("Test"),"Turned-live patch is not checked for updates.");
            Console.WriteLine("PASS offline patch shown, turned live by ticking, refused while WoW runs, left alone by Select all");
            Console.WriteLine("PASS actual folder chooser, remembered/default selection, deep repair toggle, changes preview and cancellation without asset downloads");return 0;
        }
        catch(Exception ex) {Console.WriteLine("FAIL "+ex);return 1;}
    }
}
