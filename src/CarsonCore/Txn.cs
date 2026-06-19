using System;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Transaction plumbing. Wraps the active document's database in a locked,
    /// auto-committing transaction so callers focus on the work, not the boilerplate.
    /// </summary>
    public static class Txn
    {
        public static Document ActiveDoc => Application.DocumentManager.MdiActiveDocument;
        public static Database ActiveDb => ActiveDoc.Database;

        /// <summary>
        /// Run <paramref name="body"/> inside a document lock + transaction on the active
        /// database, committing on normal return. The lock makes it safe to call from
        /// modeless contexts as well as from a command.
        /// </summary>
        public static void Run(Action<Transaction, Database> body)
        {
            Document doc = ActiveDoc;
            Database db = doc.Database;
            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                body(tr, db);
                tr.Commit();
            }
        }

        /// <summary>Value-returning overload of <see cref="Run(Action{Transaction, Database})"/>.</summary>
        public static T Run<T>(Func<Transaction, Database, T> body)
        {
            Document doc = ActiveDoc;
            Database db = doc.Database;
            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                T result = body(tr, db);
                tr.Commit();
                return result;
            }
        }

        /// <summary>
        /// Append <paramref name="ent"/> to model space and register it with the transaction.
        /// Returns the new entity's ObjectId.
        /// </summary>
        public static ObjectId AppendToModelSpace(Transaction tr, Database db, Entity ent)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
            ObjectId id = ms.AppendEntity(ent);
            tr.AddNewlyCreatedDBObject(ent, true);
            return id;
        }
    }
}
