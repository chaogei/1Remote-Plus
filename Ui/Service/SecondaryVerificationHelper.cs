using System;
using System.Threading.Tasks;
using _1RM.Utils;
using _1RM.View.Utils;
using _1RM.Utils.WindowsSdk;
using _1RM.Utils.WindowsApi.Credential;
using _1RM.Utils.WindowsSdk.PasswordVaultManager;
using Microsoft.Win32;

namespace _1RM.Service
{
    public static class SecondaryVerificationHelper
    {
        private static bool? _isEnabled = null;
        private static DateTime _lastVerifyTime = DateTime.MinValue;
        private const string _key = "SecondaryVerificationEnabled";

        public static async void Init()
        {
            var ret = await GetEnabled(_key);
            if (ret == null)
            {
                SetEnabled(false);
            }
        }


        public static async void SetEnabled(bool enable)
        {
            var success = await SetEnabled(enable, _key);
            if (success)
                _isEnabled = enable;
        }


        public static async Task<bool> GetEnabled()
        {
            if (_isEnabled != null) return (bool)_isEnabled;
            var ret = await GetEnabled(_key);
            // "never configured" (null) means OFF, matching what Init() writes for new users.
            // Previously null counted as ON, so existing installs that never touched the
            // setting were asked for Windows credentials out of the blue.
            _isEnabled = ret == true;
            return (bool)_isEnabled;
        }


        public static async Task<bool?> VerifyAsyncUi(bool defaultReturn = false, bool returnUntilOkOrCancel = true)
        {
            if (await GetEnabled() == false)
                return true;

            // If the current Windows account has no password at all, there is nothing to verify:
            // LogonUser with an empty password either succeeds outright, or fails only because of
            // ERROR_ACCOUNT_RESTRICTION (blank passwords limited to console logon) - both outcomes
            // confirm a passwordless account, so don't trap such users in an unpassable prompt.
            try
            {
                if (CredentialPrompt.LogonUser(CredentialPrompt.GetUserName(), "") == CredentialPrompt.LogonUserStatus.Success)
                {
                    _lastVerifyTime = DateTime.Now;
                    return true;
                }
            }
            catch (Exception)
            {
                // detection is best-effort; fall through to the interactive prompt
            }

            //if ((DateTime.Now - _lastVerifyTime).TotalSeconds < 30)
            //    return true;

            bool? result;
            bool widowsHelloIsOk = await WindowsHelloHelper.HelloIsAvailable() == true;
            MaskLayerController.ShowProcessingRing(IoC.Translate("Please complete the windows credentials verification"));
            string title = Assert.APP_DISPLAY_NAME + ": " + IoC.Translate("Enter your credentials");
            string message = IoC.Translate("Before proceeding with sensitive operations, we need to make sure it is you.");
            while (true)
            {
                if (!widowsHelloIsOk)
                {
                    try
                    {
                        var ret = CredentialPrompt.LogonUserWithWindowsCredential(title, message,
                            null, // new WindowInteropHelper(this).Handle
                            null, null,
                            0
                            | (uint)CredentialPrompt.PromptForWindowsCredentialsFlag.CREDUIWIN_GENERIC
                            | (uint)CredentialPrompt.PromptForWindowsCredentialsFlag.CREDUIWIN_ENUMERATE_CURRENT_USER
                        );
                        if (ret == CredentialPrompt.LogonUserStatus.Success)
                        {
                            result = true;
                        }
                        else if (ret == CredentialPrompt.LogonUserStatus.Cancel)
                        {
                            result = null;
                        }
                        else
                        {
                            result = defaultReturn;
                        }
                    }
                    catch (Exception)
                    {
                        result = defaultReturn;
                    }
                }
                else
                {
                    result = await WindowsHelloHelper.HelloVerifyAsync($"{title}\r\n{message}");
                }

                if (result != false)
                    break;
                if (returnUntilOkOrCancel == false)
                    break;

                message = IoC.Translate("Verification failed. Please try again.")
                          + "\r\n" + IoC.Translate("If your Windows account has no password, leave the password box empty and click OK.");
            }

            MaskLayerController.HideMask();
            if (result == true)
                _lastVerifyTime = DateTime.Now;
            return result;
        }


        public static void VerifyAsyncUiCallBack(Action<bool?> callBack, bool defaultReturn = false, bool returnUntilOkOrCancel = true)
        {
            Task.Factory.StartNew(async () =>
            {
                bool? result = await VerifyAsyncUi(defaultReturn, returnUntilOkOrCancel);
                callBack.Invoke(result);
            });
        }





        private static async Task<bool> SetEnabled(bool enable, string key)
        {
            var success = false;
            var value = await DataProtectionForLocal.Protect("0") ?? "";

            if (enable == false)
            {
                string password = "";
                string username = "";
                if (value.Length > 1000)
                {
                    password = UnSafeStringEncipher.EncryptOnce("0");
                }
                else if (value.Length > 500)
                {
                    password = value.Substring(0, 500);
                    username = value.Substring(500);
                }
                success = Credential.Set($@"{Assert.APP_NAME}\{key}", username, password);
            }
            else
            {
                success = Credential.Set($@"{Assert.APP_NAME}\{key}", "", "");
            }


            if (!success || enable == true)
            {
                try
                {
                    var openSubKey = Registry.CurrentUser.OpenSubKey("Software", true);
                    var appNameKey = openSubKey?.CreateSubKey(Assert.APP_NAME);
                    if (appNameKey != null)
                    {
                        appNameKey.SetValue(key, enable == false ? value : "");
                        success = true;
                    }
                }
                catch (Exception)
                {
                    success = false;
                }
            }

            if (!success || enable == true)
            {
                try
                {
                    var pvm = new PasswordVaultManagerFileSystem(AppPathHelper.Instance.LocalityDirPath);
                    if (enable == false)
                    {
                        pvm.Add(key, value);
                        success = true;
                    }
                    else
                    {
                        pvm.Remove(key);
                    }
                }
                catch (Exception)
                {
                    success = false;
                }
            }
            return success;
        }
        private static async Task<bool?> GetEnabled(string key)
        {
            try
            {
                var c = Credential.Load($@"{Assert.APP_NAME}\{key}");
                if (c != null)
                {
                    if (await DataProtectionForLocal.Unprotect(c.Password + c.Username) == "0")
                    {
                        return false;
                    }
                    if (UnSafeStringEncipher.SimpleDecrypt(c.Password + c.Username) == "0")
                    {
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception)
            {
                // ignored
            }

            try
            {
                var openSubKey = Registry.CurrentUser.OpenSubKey("Software", true);
                var appNameKey = openSubKey?.CreateSubKey(Assert.APP_NAME);
                if (appNameKey?.GetValue(key) is string txt)
                {
                    var value = await DataProtectionForLocal.Unprotect(txt);
                    return value != "0";
                }
            }
            catch (Exception)
            {
                // ignored
            }


            try
            {
                var pvm = new PasswordVaultManagerFileSystem(AppPathHelper.Instance.LocalityDirPath);
                if (pvm.Retrieve(key) is { } txt)
                {
                    var value = await DataProtectionForLocal.Unprotect(txt);
                    return value != "0";
                }
            }
            catch (Exception)
            {
                // ignored
            }

            return null;
        }

    }
}
