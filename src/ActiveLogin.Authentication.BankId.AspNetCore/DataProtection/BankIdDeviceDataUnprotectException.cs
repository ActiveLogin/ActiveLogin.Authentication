using ActiveLogin.Authentication.BankId.AspNetCore.UserContext.Device.State;

namespace ActiveLogin.Authentication.BankId.AspNetCore.DataProtection;

/// <summary>
/// Indicates that protected BankID device data could not be read.
/// </summary>
public class BankIdDeviceDataUnprotectException : Exception
{
    public BankIdDeviceDataUnprotectException()
        : base(BankIdConstants.ErrorMessages.CouldNotUnprotect(nameof(DeviceDataState)))
    {
    }
}
