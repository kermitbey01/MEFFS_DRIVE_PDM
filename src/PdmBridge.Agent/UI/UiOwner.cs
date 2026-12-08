using System.Windows.Forms;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// MessageBox / iletişim kutusu sahibi. Drive işlemi beklenirken (await) pencere kapatılabiliyor; kapanmış formu
    /// sahip vermek MessageBox.Show içinde ObjectDisposedException fırlatıyordu. Pencere kapandıysa mesaj sahipsiz gösterilir.
    /// </summary>
    internal static class UiOwner
    {
        public static IWin32Window? Of(IWin32Window? owner)
        {
            if (owner is Control c && (c.IsDisposed || c.Disposing || !c.IsHandleCreated))
                return null;
            return owner;
        }
    }
}
