using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(Recenter.RecenterCommand))]

namespace Recenter
{
    public class RecenterCommand
    {
        [CommandMethod("RECENTER", CommandFlags.Modal)]
        public void Recenter()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null) return;

            var db = doc.Database;
            var ed = doc.Editor;

            var pso = new PromptSelectionOptions
            {
                MessageForAdding = "\nSélectionnez un ou plusieurs blocs (lasso/fenêtre possible) : "
            };
            var filter = new SelectionFilter(new[]
            {
                new TypedValue((int)DxfCode.Start, "INSERT")
            });

            var psr = ed.GetSelection(pso, filter);
            if (psr.Status != PromptStatus.OK)
                return;

            using (var tr = db.TransactionManager.StartTransaction())
            {
                var selectedIds = psr.Value.GetObjectIds();
                var targetDefinitions = new HashSet<ObjectId>();

                foreach (ObjectId selId in selectedIds)
                {
                    var selectedRef = tr.GetObject(selId, OpenMode.ForRead) as BlockReference;
                    if (selectedRef == null)
                        continue;

                    ObjectId targetBtrId = selectedRef.IsDynamicBlock
                        ? selectedRef.DynamicBlockTableRecord
                        : selectedRef.BlockTableRecord;

                    targetDefinitions.Add(targetBtrId);
                }

                int changedCount = 0;
                int skippedCount = 0;
                int totalEntities = 0;
                int totalReferences = 0;

                foreach (ObjectId btrId in targetDefinitions)
                {
                    bool changed = TryRecenterBlockDefinition(tr, ed, btrId, out string blockName, out int entityCount, out int refCount);
                    if (changed)
                    {
                        changedCount++;
                        totalEntities += entityCount;
                        totalReferences += refCount;
                        ed.WriteMessage($"\nBloc \"{blockName}\" recentré : {entityCount} entité(s), {refCount} référence(s) compensée(s).");
                    }
                    else
                    {
                        skippedCount++;
                    }
                }

                if (changedCount > 0)
                {
                    ed.WriteMessage($"\nRésumé : {changedCount} définition(s) modifiée(s), {skippedCount} ignorée(s).");
                    ed.WriteMessage($"\nTotal traité : {totalEntities} entité(s), {totalReferences} référence(s).");
                    ed.WriteMessage("\nLe point 0,0,0 est centré sur chaque bloc traité sans déplacement visuel en espace objet.");
                }
                else
                {
                    ed.WriteMessage("\nAucune définition de bloc à modifier.");
                }

                tr.Commit();
            }

            ed.Regen();
        }

        private static bool TryRecenterBlockDefinition(Transaction tr, Editor ed, ObjectId btrId, out string blockName, out int entityCount, out int refCount)
        {
            blockName = string.Empty;
            entityCount = 0;
            refCount = 0;

            var btr = tr.GetObject(btrId, OpenMode.ForWrite) as BlockTableRecord;
            if (btr == null)
                return false;

            blockName = btr.Name;

            if (btr.IsLayout || btr.IsFromExternalReference)
            {
                ed.WriteMessage($"\nBloc \"{blockName}\" ignoré (layout/xref).");
                return false;
            }

            Extents3d totalExtents = new Extents3d();
            bool hasExtents = false;

            foreach (ObjectId entId in btr)
            {
                var ent = tr.GetObject(entId, OpenMode.ForRead) as Entity;
                if (ent == null)
                    continue;

                try
                {
                    Extents3d ext = ent.GeometricExtents;
                    if (!hasExtents)
                    {
                        totalExtents = ext;
                        hasExtents = true;
                    }
                    else
                    {
                        totalExtents.AddExtents(ext);
                    }
                }
                catch
                {
                }
            }

            if (!hasExtents)
            {
                ed.WriteMessage($"\nBloc \"{blockName}\" ignoré (aucune géométrie).");
                return false;
            }

            Point3d center = new Point3d(
                (totalExtents.MinPoint.X + totalExtents.MaxPoint.X) / 2.0,
                (totalExtents.MinPoint.Y + totalExtents.MaxPoint.Y) / 2.0,
                (totalExtents.MinPoint.Z + totalExtents.MaxPoint.Z) / 2.0);

            Point3d origin = btr.Origin;
            Vector3d delta = center - origin;

            if (delta.Length < 1e-9)
            {
                ed.WriteMessage($"\nBloc \"{blockName}\" déjà centré.");
                return false;
            }

            var refs = CaptureReferences(tr, btr);
            Matrix3d translation = Matrix3d.Displacement(-delta);

            foreach (ObjectId entId in btr)
            {
                var ent = tr.GetObject(entId, OpenMode.ForWrite) as Entity;
                if (ent == null)
                    continue;

                ent.TransformBy(translation);
                entityCount++;
            }

            foreach (var refData in refs)
            {
                var br = tr.GetObject(refData.RefId, OpenMode.ForWrite) as BlockReference;
                if (br == null)
                    continue;

                Point3d newPos = center.TransformBy(refData.OldBlockTransform);
                br.Position = newPos;

                RestoreAttributes(tr, refData);
                refCount++;
            }

            return true;
        }

        private static List<RefData> CaptureReferences(Transaction tr, BlockTableRecord btr)
        {
            ObjectIdCollection directRefs = btr.GetBlockReferenceIds(true, true);
            ObjectIdCollection nestedRefs = btr.GetBlockReferenceIds(false, true);

            var allRefIds = new HashSet<ObjectId>();
            foreach (ObjectId id in directRefs) allRefIds.Add(id);
            foreach (ObjectId id in nestedRefs) allRefIds.Add(id);

            var data = new List<RefData>();

            foreach (ObjectId refId in allRefIds)
            {
                if (refId.IsErased)
                    continue;

                var br = tr.GetObject(refId, OpenMode.ForRead) as BlockReference;
                if (br == null)
                    continue;

                var refData = new RefData
                {
                    RefId = refId,
                    OldBlockTransform = br.BlockTransform,
                    Attributes = new List<AttRefData>()
                };

                foreach (ObjectId attId in br.AttributeCollection)
                {
                    var att = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                    if (att == null)
                        continue;

                    refData.Attributes.Add(new AttRefData
                    {
                        AttId = attId,
                        Position = att.Position,
                        AlignmentPoint = att.AlignmentPoint,
                        IsMText = att.IsMTextAttribute,
                        HasAlignmentPoint = att.Justify != AttachmentPoint.BaseLeft
                                            && att.Justify != AttachmentPoint.TopLeft
                                            && att.Justify != AttachmentPoint.MiddleLeft
                                            && att.Justify != AttachmentPoint.BottomLeft
                    });
                }

                data.Add(refData);
            }

            return data;
        }

        private static void RestoreAttributes(Transaction tr, RefData refData)
        {
            foreach (var attData in refData.Attributes)
            {
                var att = tr.GetObject(attData.AttId, OpenMode.ForWrite) as AttributeReference;
                if (att == null)
                    continue;

                if (attData.IsMText)
                {
                    att.Position = attData.Position;
                }
                else if (attData.HasAlignmentPoint)
                {
                    att.AlignmentPoint = attData.AlignmentPoint;
                    att.Position = attData.Position;
                }
                else
                {
                    att.Position = attData.Position;
                }
            }
        }

        private class RefData
        {
            public ObjectId RefId;
            public Matrix3d OldBlockTransform;
            public List<AttRefData> Attributes;
        }

        private class AttRefData
        {
            public ObjectId AttId;
            public Point3d Position;
            public Point3d AlignmentPoint;
            public bool IsMText;
            public bool HasAlignmentPoint;
        }
    }
}
