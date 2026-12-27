using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VRMirrorTools
{
    // Offline only. Never start a capture session or poll the game's files.
    internal static class UnrealFrameCheck
    {
        internal static string Inspect(string path)
        {
            using var file = File.OpenRead(path);
            Span<byte> header = stackalloc byte[24];
            file.ReadExactly(header);
            if(file.Length > 4*1024*1024 || !header.SequenceEqual(new byte[]{
                137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,2,128,0,0,1,104}))
                throw new InvalidDataException("Expected a 640 × 360 probe PNG.");
            file.Position=0;
            using var image = new Bitmap(file);
            var area = new Rectangle(0,0,640,360);
            var bits=image.LockBits(area,ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            int min=255,max=0,lit=0,edges=0;
            try {
                var row=new byte[area.Width*4];
                for(int y=0;y<area.Height;y++){
                    Marshal.Copy(bits.Scan0+y*bits.Stride,row,0,row.Length);
                    int previous=0;
                    for(int i=0;i<row.Length;i+=4){
                        int luma=(54*row[i+2]+183*row[i+1]+19*row[i])>>8;
                        if(row[i+3]==0)luma=0;
                        min=Math.Min(luma,min);
                        max=Math.Max(luma,max);
                        if(luma>3)lit++;
                        if(i>0 && Math.Abs(previous-luma)>3)edges++;
                        previous=luma;
                    }
                }
            } finally { image.UnlockBits(bits); }
            string stats=$"640 × 360   Brightness {min}–{max}   Lit pixels {lit:N0}   Horizontal changes {edges:N0}";
            if(max-min<8 || lit<230 || edges<64)
                throw new InvalidDataException("Blank or low-detail frame. Try a lit 3D scene.\n"+stats);
            return "Visible detail detected. Check the viewpoint visually.\n"+stats;
        }

        internal static int Run(string[] args)
        {
            bool interactive=args.Length==1;
            try {
                using var picker=new OpenFileDialog{Title="Check Unreal camera frame",InitialDirectory=Path.GetTempPath(),
                    Filter="Unreal camera frames|VMT-Probe-*.png|PNG images|*.png"};
                if(interactive && picker.ShowDialog()!=DialogResult.OK)return 0;
                string path=interactive?picker.FileName:args[1];
                string result=Inspect(path);
                Console.WriteLine(result);
                if(interactive){
                    using var image=new Bitmap(path);
                    using var preview=new Form{Text="VMT · Unreal camera",ClientSize=new Size(640,430),
                        StartPosition=FormStartPosition.CenterScreen};
                    preview.Controls.Add(new PictureBox{Image=image,Dock=DockStyle.Fill,SizeMode=PictureBoxSizeMode.Zoom});
                    preview.Controls.Add(new Label{Text=result,Dock=DockStyle.Bottom,Height=70,TextAlign=ContentAlignment.MiddleCenter});
                    preview.ShowDialog();
                }
                return 0;
            } catch(Exception ex) {
                if(interactive)MessageBox.Show(ex.Message,"Unreal camera check");
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
    }
}
