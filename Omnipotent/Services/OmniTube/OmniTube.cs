using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniTube.Video_Factory;

namespace Omnipotent.Services.OmniTube
{
    public class OmniTube : OmniService
    {
        VideoFactory videoFactory;
        public OmniTube()
        {
            name = "OmniTube";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        protected override async void ServiceMain()
        {
            videoFactory = new(this);
            await videoFactory.EnsureFFmpegInstalledAsync();
        }
    }
}
