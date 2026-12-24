using System.Text;

namespace STL.LIb
{
    internal class ArrayValue : Value
    {
        private Value[] elements;
        // Null means an ordinary legacy array. A sized element kind belongs to
        // the array object, so aliases and copies cannot bypass its checks.
        private readonly string elementKind;
        internal string ElementKind { get { return elementKind; } }
        private readonly int nestedRank;
        internal int TypedRank { get { return elementKind == null ? 0 : (nestedRank == 0 ? 1 : nestedRank); } }

        internal static ArrayValue CreateTypedDimensions(Value[] args, int rank)
        {
            if (rank < 1 || rank > 8 || args.Length != rank + 1)
                throw SizedTypes.Error("Expected 1..8 dimensions and a typed initial value.");
            var fill = args[rank] as SizedNumber;
            if (fill == null) throw SizedTypes.Error("Expected a typed numeric initial value.");
            var dimensions = new int[rank];
            for (int i = 0; i < rank; i++)
            {
                var size = (SizedNumber)SizedTypes.ConvertValue("uint32", args[i], false);
                if (size.Integer < 1 || size.Integer > 10000000)
                    throw SizedTypes.Error("Typed array dimensions must be in 1..10000000.");
                dimensions[i] = (int)size.Integer;
            }
            return CreateTypedDimension(dimensions, 0, fill);
        }

        private static ArrayValue CreateTypedDimension(int[] dimensions, int depth, SizedNumber fill)
        {
            int rank = dimensions.Length - depth;
            var array = new ArrayValue(dimensions[depth], fill.Kind, rank);
            for (int i = 0; i < array.elements.Length; i++)
                array.elements[i] = rank == 1 ? (Value)fill : CreateTypedDimension(dimensions, depth + 1, fill);
            return array;
        }

        protected ArrayValue(int size, string kind, int rank)
        {
            elementKind = kind;
            nestedRank = rank;
            elements = new Value[size];
        }

        internal static ArrayValue FromLiteral(Value[] values, string kind, int rank)
        {
            if (rank == 1) return new ArrayValue(values, kind);
            var result = new ArrayValue(values.Length, kind, rank);
            for (int i = 0; i < values.Length; i++)
            {
                var child = values[i] as ArrayValue;
                if (child == null || child.TypedRank != rank - 1 || child.ElementKind != kind)
                    throw SizedTypes.Error("Incorrect typed array child.");
                if (child.nestedRank == 0)
                {
                    var fixedChild = new ArrayValue(child.elements.Length, kind, rank - 1);
                    child.elements.CopyTo(fixedChild.elements, 0);
                    child = fixedChild;
                }
                result.elements[i] = child;
            }
            return result;
        }

        internal static ArrayValue FromTypedInitializers(Value[] values)
        {
            var first = values.Length == 0 ? null : values[0] as SizedNumber;
            if (first == null) throw SizedTypes.Error("A typed array requires a numeric type prefix in its first initializer.");
            return new ArrayValue(values, first.Kind);
        }

        private ArrayValue(Value[] values, string kind)
        {
            elementKind = kind;
            elements = new Value[values.Length];
            for (int i = 0; i < values.Length; i++) Set(i, values[i]);
        }

        private Value CheckElement(Value value)
        {
            if (TypedRank > 1) throw SizedTypes.Error("Use a complete index to write a typed array element; replacing subarrays is not allowed.");
            if (elementKind != null) return SizedTypes.ConvertValue(elementKind, value, false);
            return value;
        }

        public ArrayValue(Value[] elements)
        {
            this.elements = elements;
        }

        public ArrayValue(int size)
        {
            if (size < 0)
                throw new System.Exception("Array size must be >= 0.");
            elements = new Value[size];
        }

        public ArrayValue(ArrayValue array)
        {
            if (array == null)
                throw new System.ArgumentNullException(nameof(array));
            elementKind = array.elementKind;
            nestedRank = array.nestedRank;
            elements = array.ToValues();
        }

        public ArrayValue(string text)
        {
            elements = new StringValue[text.Length];
            for(int i = 0; i < text.Length; i++)
                elements[i] = new StringValue(text[i].ToString());
        }
        public virtual int Length()
        {
            return elements.Length;
        }

        public virtual Value[] ToValues()
        {
            Value[] copy = new Value[elements.Length];
            elements.CopyTo(copy, 0);
            return copy;
        }

        public virtual Value GetValue(int index)
        {
            EnsureIndex(index);
            return elements[index];
        }

        public virtual void Set(int index, Value value)
        {
            EnsureIndex(index);
            elements[index] = CheckElement(value);
        }

        public Value GetAt(int[] indices)
        {
            if (indices == null || indices.Length == 0)
                throw new System.Exception("At least one index is required.");

            ArrayValue current = this;
            for (int i = 0; i < indices.Length - 1; i++)
            {
                Value nested = current.GetValue(indices[i]);
                if (!(nested is ArrayValue nestedArray))
                    throw new System.Exception("Array dimension mismatch.");
                current = nestedArray;
            }

            return current.GetValue(indices[indices.Length - 1]);
        }

        public void SetAt(int[] indices, Value value)
        {
            if (indices == null || indices.Length == 0)
                throw new System.Exception("At least one index is required.");

            ArrayValue current = this;
            for (int i = 0; i < indices.Length - 1; i++)
            {
                Value nested = current.GetValue(indices[i]);
                if (!(nested is ArrayValue nestedArray))
                    throw new System.Exception("Array dimension mismatch.");
                current = nestedArray;
            }

            current.Set(indices[indices.Length - 1], value);
        }

        public virtual ArrayValue Append(Value value)
        {
            if (TypedRank > 1) throw SizedTypes.Error("A multidimensional typed array cannot be appended.");
            if (elementKind != null && elements.Length >= 10000000)
                throw SizedTypes.Error("Array size out of range (0..10000000).");
            // Validate before allocating. Typed append returns a replacement
            // array, matching Native's packed allocation and alias semantics.
            Value item = CheckElement(value);
            Value[] next = new Value[elements.Length + 1];
            elements.CopyTo(next, 0);
            next[next.Length - 1] = item;
            if (elementKind != null)
            {
                var grown = new ArrayValue(0, elementKind, 0);
                grown.elements = next;
                return grown;
            }
            elements = next;
            return this;
        }

        public static ArrayValue CreateDimensions(int[] dimensions)
        {
            if (dimensions == null || dimensions.Length == 0)
                throw new System.Exception("Array dimensions are required.");

            return CreateDimension(dimensions, 0);
        }

        private static ArrayValue CreateDimension(int[] dimensions, int dimensionIndex)
        {
            int length = dimensions[dimensionIndex];
            if (length < 0)
                throw new System.Exception("Array dimensions must be >= 0.");

            ArrayValue array = new ArrayValue(length);

            if (dimensionIndex == dimensions.Length - 1)
            {
                for (int i = 0; i < length; i++)
                    array.Set(i, new NullValue());
                return array;
            }

            for (int i = 0; i < length; i++)
                array.Set(i, CreateDimension(dimensions, dimensionIndex + 1));

            return array;
        }

        private void EnsureIndex(int index)
        {
            if ((uint)index >= (uint)elements.Length)
                throw new System.Exception("Array index out of range.");
        }

        public override string ToString()
        {
            StringBuilder stringBuilder = new StringBuilder();
            foreach (Value item in elements)
            {
                stringBuilder.Append(item == null ? "null" : item.ToString());
            }
            return stringBuilder.ToString();
        }
        public virtual bool ToBool()
        {
            throw new System.NotImplementedException();
        }

        public virtual byte ToByte()
        {
            throw new System.NotImplementedException();
        }

        public virtual double ToDouble()
        {
            throw new System.NotImplementedException();
        }

        public virtual int ToInt()
        {
            throw new System.NotImplementedException();
        }

        public virtual long ToLong()
        {
            throw new System.NotImplementedException();
        }

        public virtual short ToShort()
        {
            throw new System.NotImplementedException();
        }

        public virtual ArrayValue ToArray()
        {
            return this;
        }

        public virtual StructValue ToStruct()
        {
            throw new System.NotImplementedException();
        }
    }
}
