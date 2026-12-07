namespace UnityEngine
{
    /// <summary>
    /// The vendored <c>BattleCardCatalog.Load</c> calls <c>Resources.Load</c>.
    /// The server reads the YAML asset instead, so this stays empty.
    /// </summary>
    public static class Resources
    {
        public static T Load<T>(string path) where T : Object => null;
    }
}
