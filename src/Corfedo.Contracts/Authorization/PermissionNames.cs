namespace Corfedo.Contracts.Authorization;

public static class PermissionNames
{
    public static IReadOnlyList<string> Of<T>(T permissions) where T : struct, Enum
    {
        var mask = Convert.ToUInt64(permissions);
        return Array.AsReadOnly(Enum.GetValues<T>().Where(value =>
        {
            var bit = Convert.ToUInt64(value);
            return bit != 0 && (bit & (bit - 1)) == 0 && (mask & bit) == bit;
        }).Select(value => value.ToString()).ToArray());
    }
}
