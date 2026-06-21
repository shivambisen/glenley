namespace CarsonCore
{
    /// <summary>Registers all procedural object types into the catalog. Called once at load.</summary>
    public static class CarsonTypes
    {
        private static bool registered;

        public static void RegisterAll()
        {
            if (registered)
                return;
            registered = true;

            // Doors (first registered = family default).
            TypeCatalog.Register(new ProceduralDoorSingle());
            TypeCatalog.Register(new ProceduralDoorDouble());
            TypeCatalog.Register(new ProceduralDoorSliding());
            TypeCatalog.Register(new ProceduralDoorPocket());
            TypeCatalog.Register(new ProceduralDoorOpening());

            // Windows.
            TypeCatalog.Register(new ProceduralWindowFixed());
            TypeCatalog.Register(new ProceduralWindowSliding());
            TypeCatalog.Register(new ProceduralWindowCasement());
            TypeCatalog.Register(new ProceduralWindowDoubleCasement());
            TypeCatalog.Register(new ProceduralWindowBay());
            TypeCatalog.Register(new ProceduralWindowPocket());
            TypeCatalog.Register(new ProceduralWindowOpening());

            // Stairs are path-based (freehand flights); see StairPath / StairCommands.

            // Furniture / fixture components (Stage 8). Family == generic role; learned presets
            // register into the same families via the preset backend.
            ComponentCatalog.RegisterAll();
        }
    }
}
