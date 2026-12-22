using System.Drawing;
using System.Drawing.Imaging;
using Omnipotent.Services.ComputerControl;

namespace Omnipotent.Tests.AuditFixes.P097
{
    public class FrameDeltaTests
    {
        private static byte[] Frame(Color color, int width = 640, int height = 360)
        {
            using var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp)) g.Clear(color);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }

        [Fact]
        public void SameFrame_HasNoDelta()
        {
            var frame = Frame(Color.SteelBlue);
            Assert.Equal(0, ComputerVision.FrameDelta(frame, frame), 3);
        }

        [Fact]
        public void DifferentFrames_ReportTheLuminanceDifference()
        {
            double delta = ComputerVision.FrameDelta(Frame(Color.Black), Frame(Color.FromArgb(100, 100, 100), 800, 600));
            Assert.InRange(delta, 95, 105);
        }

        [Fact]
        public void UnreadableOrMissingFrame_CountsAsChanged()
        {
            var frame = Frame(Color.White);
            Assert.Equal(255, ComputerVision.FrameDelta(frame, new byte[] { 1, 2, 3 }));
            Assert.Equal(255, ComputerVision.FrameDelta(null, frame));
        }
    }
}
