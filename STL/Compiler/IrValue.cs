using System;

namespace STL.Compiler
{
    internal enum IrValueKind
    {
        Double,
        Boolean,
        String,
        Array,
        Struct,
        Void
    }

    internal sealed class IrValue
    {
        public IrValueKind Kind { get; private set; }
        public string Operand { get; private set; }

        public IrValue(IrValueKind kind, string operand)
        {
            Kind = kind;
            Operand = operand;
        }
    }

    internal static class StlRuntimeAbi
    {
        public const string ArrayType = "%StlArray";
        public const string ArrayElementType = "double";
        public const string StringType = "i8*";

        public static string Declarations
        {
            get
            {
                return "%StlArray = type { i32, double* }\n" +
                    "declare i8* @malloc(i64)\n" +
                    "declare void @free(i8*)\n" +
                    "declare i64 @strlen(i8*)\n" +
                    "declare i8* @memcpy(i8*, i8*, i64)\n" +
                    "define i64 @stl_string_len(i8* %value) {\n" +
                    "entry:\n" +
                    "  %length = call i64 @strlen(i8* %value)\n" +
                    "  ret i64 %length\n" +
                    "}\n" +
                    "define i8* @stl_string_concat(i8* %left, i8* %right) {\n" +
                    "entry:\n" +
                    "  %leftLength = call i64 @strlen(i8* %left)\n" +
                    "  %rightLength = call i64 @strlen(i8* %right)\n" +
                    "  %contentLength = add i64 %leftLength, %rightLength\n" +
                    "  %totalLength = add i64 %contentLength, 1\n" +
                    "  %raw = call i8* @malloc(i64 %totalLength)\n" +
                    "  call i8* @memcpy(i8* %raw, i8* %left, i64 %leftLength)\n" +
                    "  %rightDestination = getelementptr inbounds i8, i8* %raw, i64 %leftLength\n" +
                    "  call i8* @memcpy(i8* %rightDestination, i8* %right, i64 %rightLength)\n" +
                    "  %terminator = getelementptr inbounds i8, i8* %raw, i64 %contentLength\n" +
                    "  store i8 0, i8* %terminator\n" +
                    "  ret i8* %raw\n" +
                    "}\n" +
                    "define i8* @stl_string_repeat(i8* %value, i32 %count) {\n" +
                    "entry:\n" +
                    "  %length = call i64 @strlen(i8* %value)\n" +
                    "  %count64 = sext i32 %count to i64\n" +
                    "  %contentLength = mul i64 %length, %count64\n" +
                    "  %totalLength = add i64 %contentLength, 1\n" +
                    "  %raw = call i8* @malloc(i64 %totalLength)\n" +
                    "  %hasContent = icmp sgt i32 %count, 0\n" +
                    "  br i1 %hasContent, label %copy, label %finish\n" +
                    "copy:\n" +
                    "  %copyIndex = phi i32 [ 0, %entry ], [ %nextIndex, %copy ]\n" +
                    "  %copyIndex64 = sext i32 %copyIndex to i64\n" +
                    "  %copyOffset = mul i64 %length, %copyIndex64\n" +
                    "  %destination = getelementptr inbounds i8, i8* %raw, i64 %copyOffset\n" +
                    "  call i8* @memcpy(i8* %destination, i8* %value, i64 %length)\n" +
                    "  %nextIndex = add i32 %copyIndex, 1\n" +
                    "  %hasNext = icmp slt i32 %nextIndex, %count\n" +
                    "  br i1 %hasNext, label %copy, label %finish\n" +
                    "finish:\n" +
                    "  %terminator = getelementptr inbounds i8, i8* %raw, i64 %contentLength\n" +
                    "  store i8 0, i8* %terminator\n" +
                    "  ret i8* %raw\n" +
                    "}\n" +
                    "define %StlArray* @stl_string_to_array(i8* %value) {\n" +
                    "entry:\n" +
                    "  %length = call i64 @strlen(i8* %value)\n" +
                    "  %length32 = trunc i64 %length to i32\n" +
                    "  %arrayRaw = call i8* @malloc(i64 16)\n" +
                    "  %array = bitcast i8* %arrayRaw to %StlArray*\n" +
                    "  %lengthPtr = getelementptr inbounds %StlArray, %StlArray* %array, i32 0, i32 0\n" +
                    "  store i32 %length32, i32* %lengthPtr\n" +
                    "  %bytes = mul i64 %length, 8\n" +
                    "  %dataRaw = call i8* @malloc(i64 %bytes)\n" +
                    "  %data = bitcast i8* %dataRaw to double*\n" +
                    "  %dataPtr = getelementptr inbounds %StlArray, %StlArray* %array, i32 0, i32 1\n" +
                    "  store double* %data, double** %dataPtr\n" +
                    "  br label %copy\n" +
                    "copy:\n" +
                    "  %index = phi i32 [ 0, %entry ], [ %nextIndex, %copy ]\n" +
                    "  %index64 = sext i32 %index to i64\n" +
                    "  %hasNext = icmp ult i64 %index64, %length\n" +
                    "  br i1 %hasNext, label %write, label %finish\n" +
                    "write:\n" +
                    "  %source = getelementptr inbounds i8, i8* %value, i32 %index\n" +
                    "  %byte = load i8, i8* %source\n" +
                    "  %byte32 = zext i8 %byte to i32\n" +
                    "  %number = uitofp i32 %byte32 to double\n" +
                    "  %destination = getelementptr inbounds double, double* %data, i32 %index\n" +
                    "  store double %number, double* %destination\n" +
                    "  %nextIndex = add i32 %index, 1\n" +
                    "  br label %copy\n" +
                    "finish:\n" +
                    "  ret %StlArray* %array\n" +
                    "}\n" +
                    "define %StlArray* @stl_array_new(i32 %length) {\n" +
                    "entry:\n" +
                    "  %arrayRaw = call i8* @malloc(i64 16)\n" +
                    "  %array = bitcast i8* %arrayRaw to %StlArray*\n" +
                    "  %lengthPtr = getelementptr inbounds %StlArray, %StlArray* %array, i32 0, i32 0\n" +
                    "  store i32 %length, i32* %lengthPtr\n" +
                    "  %length64 = sext i32 %length to i64\n" +
                    "  %bytes = mul i64 %length64, 8\n" +
                    "  %dataRaw = call i8* @malloc(i64 %bytes)\n" +
                    "  %data = bitcast i8* %dataRaw to double*\n" +
                    "  %dataPtr = getelementptr inbounds %StlArray, %StlArray* %array, i32 0, i32 1\n" +
                    "  store double* %data, double** %dataPtr\n" +
                    "  ret %StlArray* %array\n" +
                    "}\n" +
                    "define i32 @stl_array_len(%StlArray* %array) {\n" +
                    "entry:\n" +
                    "  %lengthPtr = getelementptr inbounds %StlArray, %StlArray* %array, i32 0, i32 0\n" +
                    "  %length = load i32, i32* %lengthPtr\n" +
                    "  ret i32 %length\n" +
                    "}\n" +
                    "define double @stl_array_get(%StlArray* %array, i32 %index) {\n" +
                    "entry:\n" +
                    "  %dataPtr = getelementptr inbounds %StlArray, %StlArray* %array, i32 0, i32 1\n" +
                    "  %data = load double*, double** %dataPtr\n" +
                    "  %elementPtr = getelementptr inbounds double, double* %data, i32 %index\n" +
                    "  %element = load double, double* %elementPtr\n" +
                    "  ret double %element\n" +
                    "}\n" +
                    "define void @stl_array_set(%StlArray* %array, i32 %index, double %value) {\n" +
                    "entry:\n" +
                    "  %dataPtr = getelementptr inbounds %StlArray, %StlArray* %array, i32 0, i32 1\n" +
                    "  %data = load double*, double** %dataPtr\n" +
                    "  %elementPtr = getelementptr inbounds double, double* %data, i32 %index\n" +
                    "  store double %value, double* %elementPtr\n" +
                    "  ret void\n" +
                    "}\n";
            }
        }
    }
}
